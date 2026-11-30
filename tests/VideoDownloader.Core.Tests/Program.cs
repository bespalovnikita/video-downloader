using System.Text.Json;
using VideoDownloader.Native;

QueueStartPlanTests.Run();
DownloadProgressPlanTests.Run();

Require(Enumerable.Range(0,4).Select(attempt=>YtDlpRetryPolicy.RetryDelaySeconds(attempt,false))
    .SequenceEqual(new int?[]{5,10,20,null}),"Transient failures must use the same three delays and then exhaust the budget.");
Require(Enumerable.Range(0,14).Select(attempt=>YtDlpRetryPolicy.RetryDelaySeconds(attempt,true))
    .SequenceEqual(new int?[]{5,10,20,40,60,60,60,60,60,60,60,60,60,null}),
    "A resumable late transfer may use exactly ten additional delays capped at 60 seconds.");
Require(!YtDlpOutputParser.IsTransient("HTTP Error 403: connection reset") &&
    !YtDlpOutputParser.IsTransient("Requested format is not available"),
    "Permanent failures must win over transient phrases.");
Console.WriteLine("PASS: bounded retry delays and precedence for permanent failures");

var legacy=JsonSerializer.Deserialize<SessionSnapshot>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"fixtures","session-v1.json")))!;
Require(legacy.Version==1 && legacy.Queue.Count==6 && legacy.Queue[0].Status=="Interrupted" &&
    legacy.Queue[^1].Status=="Completed","The portable core model must read the legacy checkpoint shape.");
var oldOptions=JsonSerializer.Deserialize<DownloadOptions>("{}");
Require(oldOptions is {ShowVideoTitles:false, ShowDisabledActionHints:true},"An old checkpoint must keep the original settings defaults.");

var row=legacy.Queue[0];
var changes=new List<string?>();
row.PropertyChanged+=(_,e)=>changes.Add(e.PropertyName);
row.Progress=25;
Require(changes.SequenceEqual(new[]{nameof(DownloadItem.Progress)}),"Core observers must work without a window or dispatcher.");

var scheduled=new Queue<Action>();
try
{
    DownloadItem.DispatchPropertyChange=(changed,name)=>scheduled.Enqueue(()=>changed.NotifyPropertyChange(name));
    row.Progress=26;
    Require(changes.Count==1 && scheduled.Count==1,"A desktop adapter must be able to defer a notification.");
    scheduled.Dequeue()();
    Require(changes.Count==2 && row.Progress==26,"The adapter must deliver the change from the original record.");
}
finally { DownloadItem.DispatchPropertyChange=null; }

var written=JsonSerializer.Serialize(row);
Require(!written.Contains("DispatchPropertyChange",StringComparison.Ordinal) &&
    JsonSerializer.Deserialize<DownloadItem>(written) is {Progress:26,Status:"Interrupted"},
    "The dispatch hook must stay out of saved checkpoints.");
Console.WriteLine("PASS: legacy checkpoint model and property notifications run on .NET without WPF");

static void Require(bool condition,string message)
{
    if(!condition)throw new InvalidOperationException(message);
}
