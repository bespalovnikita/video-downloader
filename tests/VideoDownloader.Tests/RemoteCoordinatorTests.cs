using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using VideoDownloader.Native;

internal static class RemoteCoordinatorTests
{
    private const string Prefix="https://remote-coordinator.invalid/";
    private const string ControlVariable="VD_REMOTE_COORDINATOR_CONTROL";

    internal static bool TryRunFixture(string[] args)
    {
        string? url=args.LastOrDefault();
        if(url?.StartsWith(Prefix,StringComparison.Ordinal)!=true)return false;
        string name=url[Prefix.Length..];
        Require(name.Length>0 && name.All(c=>char.IsAsciiLetterOrDigit(c) || c=='-'),"Unexpected fixture URL.");
        string control=Environment.GetEnvironmentVariable(ControlVariable) ??
            throw new InvalidOperationException("Missing fixture control directory.");
        string template=args[Array.IndexOf(args,"-o")+1];
        Require(args.Contains("-N") && args[Array.IndexOf(args,"-N")+1]=="8" &&
            args.Contains("--http-chunk-size") && args[Array.IndexOf(args,"--http-chunk-size")+1]=="4M" &&
            args.Contains("--limit-rate") && args[Array.IndexOf(args,"--limit-rate")+1]=="5M" &&
            Path.GetFileName(template)=="%(id)s.%(ext)s","Local workers must still use the chosen additional options.");
        string media=Path.Combine(Path.GetDirectoryName(template)!,name+".mp4");
        File.WriteAllText(media,"LOCAL FIXTURE MEDIA");
        File.WriteAllText(Path.Combine(control,name+"."+Environment.ProcessId+".starts"),"started");
        while(!File.Exists(Path.Combine(control,name+".release")))Thread.Sleep(20);
        Console.WriteLine("__VD_FILE__:"+media);
        return true;
    }

    internal static async Task RunAsync()
    {
        string root=Path.Combine(Path.GetTempPath(),"vd-remote-coordinator-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string? previous=Environment.GetEnvironmentVariable(ControlVariable);
        Environment.SetEnvironmentVariable(ControlVariable,root);
        try
        {
            await SharesQueueAsync(root);
            await SubmitsWholeSelectionBeforeFreeingWorkerAsync(root);
            await KeepsExplicitJobOnServerAsync(root);
            await PicksUpFailedJobWhileRemoteWorkerWaitsAsync(root);
            await RecoversRemoteFailureUsingLocalWorkerAsync(root);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ControlVariable,previous);
            Directory.Delete(root,true);
        }
        Console.WriteLine("PASS: shared Windows queue, four VPS slots, local fallback, assigned result recovery, and verified publication before acknowledgement");
    }

    private static async Task SharesQueueAsync(string root)
    {
        var data=new AppPersistence(Path.Combine(root,"profile"));
        var options=new DownloadOptions
        {
            Output=Path.Combine(root,"output"),Threads="1",Fragments="8",UseHttpChunks=true,RateLimit="5M",
            FilenameTemplate="%(id)s.%(ext)s"
        };
        var local=Row("local");
        var first=Row("vps-first");
        var second=Row("vps-second");
        var collection=Row("vps-declined");
        var recovered=Row("vps-recovered");
        recovered.Selection=new DownloadSelection(recovered.Url,new DownloadSection(1,2),DurationSeconds:5);
        var invalid=Row("vps-invalid");
        var initial=new[]{local,first,second,collection,recovered};
        var rows=initial.Append(invalid).ToArray();
        var remote=new FixtureClient(data,root,recovered,collection,invalid);
        var remoteSpeeds=new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
        string executable=Path.Combine(AppContext.BaseDirectory,typeof(RemoteCoordinatorTests).Assembly.GetName().Name+
            (OperatingSystem.IsWindows()?".exe":""));
        await using var engine=new DownloadCoordinator(executable,data,options,row=>
        {
            if(row.Speed.Length>0 && row.Slot.StartsWith("VPS ",StringComparison.Ordinal))remoteSpeeds[row.Url]=row.Speed;
        },_=>{},null,remote);
        foreach(var row in initial)Require(engine.Add(row),"The initial mixed queue must admit every row.");
        Task run=engine.RunAsync();
        try
        {
            await UntilAsync(()=>LocalStarts(root,local)==1 && remote.Active==4,
                "One real local child and four server tasks must be held concurrently.");
            Require(remote.Starts(first)==1 && remote.Starts(second)==1 &&
                remote.Starts(collection)==1 && remote.Starts(recovered)==1 &&
                !remote.Supports(recovered,options) && local.Slot=="T1" &&
                initial.Skip(1).All(row=>row.Slot.StartsWith("VPS ",StringComparison.Ordinal)),
                "The stored assignment must reach a server slot despite the changed selection.");
            Require(engine.Add(invalid),"The running session must accept another queued task.");
            await Task.Delay(150);
            Require(remote.Starts(invalid)==0 && LocalStarts(root,invalid)==0,
                "A fifth server task must wait while all four slots and the local worker are occupied.");

            remote.Release(collection);
            await UntilAsync(()=>remote.Starts(invalid)==1 && collection.Status=="Queued",
                "A confirmed server refusal must release its slot and queue one local attempt.");
            Require(LocalStarts(root,collection)==0 && engine.Outstanding==rows.Length,
                "Fallback must obey the local worker cap and retain its outstanding admission.");
            ReleaseLocal(root,local);
            await UntilAsync(()=>LocalStarts(root,collection)==1,
                "The local attempt must start after the ordinary worker becomes available.");
            ReleaseLocal(root,collection);
            foreach(var row in new[]{first,second,recovered,invalid})remote.Release(row);
            await run.WaitAsync(TimeSpan.FromSeconds(25));

            var completed=rows.Where(row=>!ReferenceEquals(row,invalid)).ToArray();
            var history=data.ReadHistoryLibrary().Entries;
            Require(completed.All(row=>row.Status=="Completed" && row.AttemptFinished && File.Exists(row.Path)) &&
                engine.Outstanding==0 && engine.Completed==completed.Length && history.Count==completed.Length &&
                history.Select(result=>result.Url).ToHashSet(StringComparer.Ordinal).SetEquals(completed.Select(row=>row.Url)),
                "Every verified publication must finish through the common success and history owner once.");
            Require(invalid.Status=="Failed" && invalid.AttemptFinished && invalid.Path.Length==0 && invalid.StageDir.Length==0,
                "A complete transfer containing invalid media must fail local verification and clean its own staging.");
            Require(rows.All(row=>row.Speed.Length==0) && new[]{first,second,recovered,invalid}.All(row=>
                remoteSpeeds.GetValueOrDefault(row.Url)=="1.5 MiB/s"),
                "Windows rows must display the VPS-to-PC rate while receiving and clear it when reception ends.");
            Require(recovered.CompletedSelection is null && !recovered.IsPartialResult && recovered.Selection?.IsPartial==true,
                "The recovered full result must not inherit the row's later fragment selection.");
            Require(rows.All(row=>remote.Starts(row)==(ReferenceEquals(row,local)?0:1)) &&
                rows.All(row=>LocalStarts(root,row)==(ReferenceEquals(row,local)||ReferenceEquals(row,collection)?1:0)),
                "Stale queue tokens must never introduce a second claim or a local download of a server result.");
            Require(remote.Peak==4 && rows.All(row=>remote.Acknowledgements(row)==
                (ReferenceEquals(row,first)||ReferenceEquals(row,second)||ReferenceEquals(row,recovered)?1:0)),
                "Only valid and locally published server results may be acknowledged.");
        }
        finally
        {
            engine.Stop();
            foreach(var row in rows)
            {
                ReleaseLocal(root,row);
                remote.Release(row);
            }
            await run.WaitAsync(TimeSpan.FromSeconds(25));
        }
    }

    private static async Task SubmitsWholeSelectionBeforeFreeingWorkerAsync(string root)
    {
        var data=new AppPersistence(Path.Combine(root,"selection-profile"));
        var rows=Enumerable.Range(0,6).Select(index=>Row($"selected-{index}")).ToArray();
        var options=new DownloadOptions
        {
            Output=Path.Combine(root,"output"),Threads="1",AllowFreshRemoteDownloads=false,
            ServerOnlyRows=rows.ToHashSet()
        };
        var remote=new FixtureClient(data,root,Row("unused-owned"),Row("unused-collection"),Row("unused-invalid"),
            recordSelection:true);
        await using var engine=new DownloadCoordinator("must-not-start.exe",data,options,_=>{},_=>{},null,remote);
        foreach(var row in rows)Require(engine.Add(row),"Every selected row must be admitted.");
        var run=engine.RunAsync();
        try
        {
            await UntilAsync(()=>remote.Submitted.Count==rows.Length && remote.Starts(rows[0])==1,
                "All selected rows must reach the VPS even while the only Windows receive worker is occupied.");
            Require(remote.Submitted.SequenceEqual(rows) && rows.Skip(1).All(row=>remote.Starts(row)==0),
                "Submission must preserve queue order and run independently of receive slots.");
            Require(await engine.SkipAsync(rows[4]),"A submitted row waiting for a receive worker must be skippable.");
            Require(remote.Cancelled.Contains(rows[4]),"Skipping the queued Windows row must cancel its VPS assignment.");
        }
        finally
        {
            engine.Stop();
            foreach(var row in rows)remote.Release(row);
            await run.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static async Task KeepsExplicitJobOnServerAsync(string root)
    {
        var row=Row("explicit-declined");
        var data=new AppPersistence(Path.Combine(root,"explicit-profile"));
        var options=new DownloadOptions
        {
            Output=Path.Combine(root,"explicit-output"),Threads="1",
            AllowFreshRemoteDownloads=false,ServerOnlyRows=new HashSet<DownloadItem>{row}
        };
        var remote=new FixtureClient(data,root,Row("unused-recovered"),row,Row("unused-invalid"));
        await using var engine=new DownloadCoordinator("must-not-start.exe",data,options,_=>{},_=>{},null,remote);
        Require(engine.Add(row),"The explicit job must be admitted with automatic splitting disabled.");
        remote.Release(row);
        await engine.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Require(row.Status=="Failed" && remote.Starts(row)==1 && LocalStarts(root,row)==0 &&
            row.RawError.Contains("коллекцию",StringComparison.Ordinal) && engine.Outstanding==0,
            "A rejected explicit server job must report the rejection and never start a local worker.");
    }

    private static async Task PicksUpFailedJobWhileRemoteWorkerWaitsAsync(string root)
    {
        var connection=new RemoteDownloadConnection(new Uri("https://example.invalid/"),"test","test");
        var data=new AppPersistence(Path.Combine(root,"pickup-profile"));
        var options=new DownloadOptions{Output=Path.Combine(root,"output"),Threads="1",RemoteConnection=connection};
        var failed=Row("vps-pickup-failed");
        var waiting=Row("vps-pickup-waiting");
        options.ServerOnlyRows=new HashSet<DownloadItem>{waiting};
        var remote=new FixtureClient(data,root,failed,Row("unused-collection"),Row("unused-invalid"),failFirstRecovery:true);
        await using var engine=new DownloadCoordinator("must-not-start.exe",data,options,_=>{},_=>{},null,remote);
        Require(engine.Add(failed),"The original remote attempt must be admitted.");
        remote.Release(failed);
        var run=engine.RunAsync();
        try
        {
            await UntilAsync(()=>failed.Status=="Failed" && failed.AttemptFinished,
                "The original pickup must fail before the next job starts.");
            Require(engine.Add(waiting),"The active session must admit the waiting job.");
            await UntilAsync(()=>remote.Starts(waiting)==1,
                "The only regular worker must be occupied before recovery starts.");
            Require(!engine.TryStartRemotePickup(failed,new string('b',32),connection),"A different server result must not be claimed.");
            Require(engine.TryStartRemotePickup(failed,FixtureClient.RecoveryId,connection),
                "Manual pickup must bypass the occupied remote worker.");
            Require(!engine.TryStartRemotePickup(failed,FixtureClient.RecoveryId,connection),
                "Another pickup must not race the claimed transfer.");
            await UntilAsync(()=>failed.AttemptFinished && remote.Acknowledgements(failed)==1,
                "The existing result must be verified, published and acknowledged before the waiting worker is released.");
            Require(failed.Status=="Completed" && failed.RawError.Length==0 && File.Exists(failed.Path) &&
                remote.Starts(failed)==2 && waiting.Status=="Running","Recovery must complete the original row while the queue remains active.");
        }
        finally
        {
            engine.Stop();
            remote.Release(waiting);
            await run.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static async Task RecoversRemoteFailureUsingLocalWorkerAsync(string root)
    {
        var data=new AppPersistence(Path.Combine(root,"local-vps-recovery-profile"));
        var row=Row("vps-local-recovery");
        var waiting=Row("vps-recovery-other");
        var options=new DownloadOptions
        {
            Output=Path.Combine(root,"output"),Threads="1",Fragments="8",UseHttpChunks=true,
            RateLimit="5M",FilenameTemplate="%(id)s.%(ext)s",
            ServerOnlyRows=new HashSet<DownloadItem>{waiting}
        };
        var remote=new FixtureClient(data,root,row,Row("unused-collection"),Row("unused-invalid"),failFirstRecovery:true);
        string executable=Path.Combine(AppContext.BaseDirectory,typeof(RemoteCoordinatorTests).Assembly.GetName().Name+
            (OperatingSystem.IsWindows()?".exe":""));
        await using var engine=new DownloadCoordinator(executable,data,options,_=>{},_=>{},null,remote);
        Require(engine.Add(row),"The original server download must be admitted.");
        remote.Release(row);
        var run=engine.RunAsync();
        try
        {
            await UntilAsync(()=>row.CanRecoverVpsFailure,"The original remote download must fail before local recovery.");
            Require(engine.Add(waiting),"An unrelated VPS job must keep the session open.");
            Require(engine.TryStartLocalVpsRecovery(row,new LocalVpsRecovery(null,null)),
                "The active session must accept the local recovery.");
            await UntilAsync(()=>LocalStarts(root,row)==1,"Recovery must start the source downloader locally.");
            ReleaseLocal(root,row);
            await UntilAsync(()=>row.Status=="Completed" && row.AttemptFinished,"The local worker must publish its result.");
            Require(remote.Starts(row)==1 && remote.Acknowledgements(row)==0 && row.Slot=="T1",
                "The retained remote assignment must never re-route the explicit local recovery.");
        }
        finally
        {
            engine.Stop();
            ReleaseLocal(root,row);
            remote.Release(waiting);
            await run.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private sealed class FixtureClient(AppPersistence data,string root,DownloadItem recovered,DownloadItem collection,DownloadItem invalid,
        bool failFirstRecovery=false,bool recordSelection=false) :IRemoteDownloadClient
    {
        private readonly ConcurrentDictionary<DownloadItem,TaskCompletionSource> _gates=new();
        private readonly ConcurrentDictionary<DownloadItem,int> _starts=new();
        private readonly ConcurrentDictionary<DownloadItem,int> _acknowledgements=new();
        private readonly ConcurrentDictionary<string,DownloadItem> _jobs=new(StringComparer.Ordinal);
        private readonly object _sync=new();
        private volatile bool _prepared;
        private int _active,_peak;

        internal const string RecoveryId="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public int MaxConcurrent=>failFirstRecovery || recordSelection?1:4;
        internal ConcurrentQueue<DownloadItem> Submitted{get;}=new();
        internal ConcurrentQueue<DownloadItem> Cancelled{get;}=new();
        public Task<bool> SubmitSelectedAsync(DownloadItem row,DownloadOptions options,CancellationToken token)
        {
            if(recordSelection)Submitted.Enqueue(row);
            return Task.FromResult(recordSelection);
        }
        public Task CancelSelectedSubmissionAsync(DownloadItem row)
        {
            if(recordSelection)Cancelled.Enqueue(row);
            return Task.CompletedTask;
        }
        internal int Active=>Volatile.Read(ref _active);
        internal int Peak=>Volatile.Read(ref _peak);
        public bool IsAvailable=>_prepared;
        internal int Starts(DownloadItem row)=>_starts.GetValueOrDefault(row);
        internal int Acknowledgements(DownloadItem row)=>_acknowledgements.GetValueOrDefault(row);
        public Task PrepareAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _prepared=true;
            return Task.CompletedTask;
        }
        public bool Supports(DownloadItem row,DownloadOptions options)=>
            row.Url.StartsWith(Prefix+"vps-",StringComparison.Ordinal) && RemoteDownloadRequest.For(row,options) is not null;
        public bool OwnsAssignment(DownloadItem row)=>_prepared && ReferenceEquals(row,recovered);
        public bool OwnsAssignment(DownloadItem row,string jobId)=>OwnsAssignment(row) && jobId==RecoveryId;
        internal void Release(DownloadItem row)=>Gate(row).TrySetResult();
        private TaskCompletionSource Gate(DownloadItem row)=>_gates.GetOrAdd(row,_=>new(TaskCreationOptions.RunContinuationsAsynchronously));

        public async Task<RemoteDownloadArtifact> DownloadAsync(DownloadItem row,DownloadOptions options,string stage,
            Func<CancellationToken,Task> waitForResume,Action<RemoteDownloadProgress> progress,CancellationToken token)
        {
            Require(_prepared,"The server worker must use the prepared client.");
            _starts.AddOrUpdate(row,1,(_,count)=>count+1);
            lock(_sync) { _active++;_peak=Math.Max(_peak,_active); }
            try
            {
                progress(new(RemoteDownloadStage.Downloading,25,0,0));
                await Gate(row).Task.WaitAsync(token);
                await waitForResume(token);
                if(failFirstRecovery && ReferenceEquals(row,recovered))
                {
                    if(Starts(row)==1)throw new IOException("Transfer was interrupted.");
                    Require(options.ReconnectServerOnly && options.RemotePickupJobId==RecoveryId,
                        "Manual recovery must use the exact result and never submit another source download.");
                }
                if(ReferenceEquals(row,collection))throw new RemoteDownloadUnsupportedException();
                string path=Path.Combine(stage,Name(row)+".wav");
                if(ReferenceEquals(row,invalid))File.WriteAllText(path,"RECEIVED INVALID MEDIA");
                else WriteWave(path);
                long size=new FileInfo(path).Length;
                progress(new(RemoteDownloadStage.Receiving,100,size,size,1_572_864));
                string id=Guid.NewGuid().ToString("N");
                _jobs[id]=row;
                return new(id,path,Name(row),size);
            }
            finally{lock(_sync)_active--;}
        }

        public Task AcknowledgeAsync(RemoteDownloadArtifact artifact,string publishedPath,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var row=_jobs[artifact.JobId];
            Require(row.Status=="Completed" && row.Path==publishedPath && row.OwnedPaths.SequenceEqual(new[]{publishedPath}) &&
                OwnedFiles.Inside(Path.Combine(root,"output"),publishedPath) && new FileInfo(publishedPath).Length==artifact.Size &&
                !File.Exists(artifact.MediaPath) && data.ReadHistory().ContainsKey(row.Url),
                "Receipt must follow the common checked publication, ownership manifest, and success history.");
            _acknowledgements.AddOrUpdate(row,1,(_,count)=>count+1);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private static void WriteWave(string path)
    {
        const int sampleRate=8000,bytes=1600;
        using var output=new BinaryWriter(File.Create(path));
        output.Write(Encoding.ASCII.GetBytes("RIFF"));output.Write(36+bytes);
        output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));output.Write(16);
        output.Write((short)1);output.Write((short)1);output.Write(sampleRate);output.Write(sampleRate*2);
        output.Write((short)2);output.Write((short)16);
        output.Write(Encoding.ASCII.GetBytes("data"));output.Write(bytes);output.Write(new byte[bytes]);
    }

    private static DownloadItem Row(string name)=>new(){Url=Prefix+name};
    private static string Name(DownloadItem row)=>row.Url[Prefix.Length..];
    private static int LocalStarts(string root,DownloadItem row)=>Directory.GetFiles(root,Name(row)+".*.starts").Length;
    private static void ReleaseLocal(string root,DownloadItem row)=>File.WriteAllText(Path.Combine(root,Name(row)+".release"),"");
    private static async Task UntilAsync(Func<bool> condition,string message)
    {
        var elapsed=Stopwatch.StartNew();
        while(!condition() && elapsed.Elapsed<TimeSpan.FromSeconds(15))await Task.Delay(20);
        Require(condition(),message);
    }
    private static void Require(bool condition,string message)
    {if(!condition)throw new InvalidOperationException("Remote coordinator test: "+message);}
}
