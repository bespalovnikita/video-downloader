using VideoDownloader.Native;

if(args is not [var phase,var address,var user,var password,var root,var source])
    throw new ArgumentException("Expected phase, server address, fixture credentials, workspace and source URL.");

using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(25));
var token=deadline.Token;
var connection=new RemoteDownloadConnection(new Uri(address),user,password);
var persistence=new AppPersistence(Path.Combine(root,"windows-profile"));
using var client=new RemoteDownloadClient(connection,persistence,Console.WriteLine);
await client.PrepareAsync(token);
Require(client.IsAvailable && client.MaxConcurrent==2,"The Windows client must negotiate v1 with two slots.");

string published=Path.Combine(root,"published.mp4");
switch(phase)
{
    case "receive":
        var row=new DownloadItem{Url=source};
        string stage=Directory.CreateDirectory(Path.Combine(root,"windows-stage")).FullName;
        var options=new DownloadOptions{EmbedMetadata=false,EmbedChapters=false};
        var result=await client.DownloadAsync(row,options,stage,_=>Task.CompletedTask,_=>{},token);
        Require(client.OwnsAssignment(row,result.JobId),"The assignment must remain durable before publication.");
        var before=await RemoteDownloadClient.ListQueueAsync(connection,null,token);
        Require(before.Jobs.Length==2 && before.Jobs.All(job=>job.State=="completed") &&
            before.UnclaimedBytes==2*result.Size,"The ready file must still count towards quota before the receipt.");
        File.Move(result.MediaPath,published);
        CheckBytes();
        try
        {
            await client.AcknowledgeAsync(result,published,token);
            throw new InvalidOperationException("The fixture must sever every initial receipt response.");
        }
        catch(HttpRequestException) when(!token.IsCancellationRequested) { }
        break;
    case "replay":
        var after=await RemoteDownloadClient.ListQueueAsync(connection,null,token);
        Require(after.Jobs.Length==2 && after.Jobs.Count(job=>job.State=="received")==1 &&
            after.UnclaimedBytes==new FileInfo(published).Length,"Replaying the receipt must release exactly one file's quota.");
        CheckBytes();
        break;
    case "legacy":
        var capability=await RemoteDownloadClient.CheckConnectionAsync(connection,token);
        Require(capability.FreeDiskBytes is null,"A v1 response without optional disk information must remain compatible.");
        break;
    default: throw new ArgumentException("Unknown contract scenario phase.");
}

void CheckBytes()=>Require(File.ReadAllBytes(published).SequenceEqual(File.ReadAllBytes(Path.Combine(root,"fixture.mp4"))),
    "The resumed file must match the fixture byte-for-byte.");

static void Require(bool condition,string message)
{
    if(!condition)throw new InvalidOperationException(message);
}
