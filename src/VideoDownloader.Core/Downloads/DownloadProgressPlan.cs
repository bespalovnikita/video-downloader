namespace VideoDownloader.Native;

// A percentage from yt-dlp belongs to one selected format, not to the finished
// output file. Keep the component fractions separate; never turn a completed
// video stream followed by an empty audio stream into a new file download.
internal sealed class DownloadProgressPlan
{
    private YtDlpOutputEvent.Plan? _plan;
    private readonly HashSet<string> _selected=new(StringComparer.Ordinal);
    private readonly Dictionary<string,(double Raw,double Shown,long? Bytes)> _fractions=new(StringComparer.Ordinal);
    private readonly List<string> _observed=[];
    private string? _combined;
    internal double TransferPercent{get;private set;}

    internal void Reset()
    {
        _plan=null;_selected.Clear();_combined=null;_fractions.Clear();_observed.Clear();TransferPercent=0;
    }

    internal void Begin(YtDlpOutputEvent.Plan plan)
    {
        // A resumed invocation can repeat the plan before reporting the
        // first stream. Keep the samples belonging to this same material.
        if(_plan is {} current && plan.MediaId.Length>0 && (!plan.IsCollection || plan.MediaIndex>0) &&
            current.MediaId==plan.MediaId && current.MediaIndex==plan.MediaIndex && current.MediaCount==plan.MediaCount &&
            current.IsCollection==plan.IsCollection && current.FormatIds.SequenceEqual(plan.FormatIds,StringComparer.Ordinal))
            return;
        Reset();
        _plan=plan;
        if(plan.MediaId.Length==0)return;
        foreach(string format in plan.FormatIds)_selected.Add(plan.MediaId+":"+format);
        // FFmpeg can download all selected streams together for a video range.
        if(_selected.Count>1)_combined=plan.MediaId+":"+string.Join("+",plan.FormatIds);
    }

    internal bool Accepts(YtDlpOutputEvent.Progress progress)=>
        _selected.Count==0 || _selected.Contains(progress.Component) || progress.Component==_combined;

    internal (double Percent,string Detail) Observe(YtDlpOutputEvent.Progress progress,double previous)
    {
        bool combined=progress.Component==_combined;
        if(!combined && !_observed.Contains(progress.Component,StringComparer.Ordinal))_observed.Add(progress.Component);
        int part=combined?1:_observed.IndexOf(progress.Component)+1;
        int parts=Math.Max(_plan?.FormatIds.Count??0,_observed.Count);
        double percent=previous;
        double shown=0;
        if(progress.PercentKnown)
        {
            double raw=Math.Clamp(progress.Percent,0,100);
            long? bytes=progress.DownloadedBytesKnown?progress.DownloadedBytes:null;
            var prior=_fractions.GetValueOrDefault(progress.Component);
            // yt-dlp can revise a total-byte estimate upward even as more
            // bytes arrive. Preserve real counter resets and the raw percent.
            shown=bytes is long current && prior.Bytes is long earlier && current>=earlier
                ?Math.Max(prior.Shown,raw):raw;
            _fractions[progress.Component]=(raw,shown,bytes);
            if(_plan is null)
            {
                TransferPercent=raw;
                percent=Math.Min(99,shown);
            }
            else
            {
                double rawTotal=combined?raw:_fractions.Where(pair=>pair.Key!=_combined).Sum(pair=>pair.Value.Raw)/parts;
                double shownTotal=combined?shown:_fractions.Where(pair=>pair.Key!=_combined).Sum(pair=>pair.Value.Shown)/parts;
                TransferPercent=ScaleForCollection(rawTotal);
                percent=ScaleForCollection(shownTotal)*0.99;
            }
        }
        string kind=CodecPresent(progress.VideoCodec)
            ? CodecPresent(progress.AudioCodec) ? ErrorMessages.Text("Видео и аудио","Video and audio") : ErrorMessages.Text("Видео","Video")
            : CodecPresent(progress.AudioCodec) ? ErrorMessages.Text("Аудио","Audio") : ErrorMessages.Text("Поток","Stream");
        string partPercent=progress.PercentKnown ? shown.ToString("0.0",System.Globalization.CultureInfo.CurrentCulture)+"%" : "?";
        string detail=$"{kind} {part}/{(combined?1:parts)} · {partPercent}";
        if(_plan is {MediaIndex:>0,MediaCount:>1})
            detail=ErrorMessages.Text($"Материал {_plan.MediaIndex}/{_plan.MediaCount}",$"Item {_plan.MediaIndex}/{_plan.MediaCount}")+" · "+detail;
        return (percent,detail);
    }

    private double ScaleForCollection(double percent)=>_plan is {MediaIndex:>0,MediaCount:>1} plan
        ?(100d*(plan.MediaIndex-1)+percent)/plan.MediaCount:percent;

    private static bool CodecPresent(string value)=>value.Length>0 && value is not "none" and not "NA" and not "N/A";
}
