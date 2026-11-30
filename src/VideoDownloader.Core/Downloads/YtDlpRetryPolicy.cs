namespace VideoDownloader.Native;

internal static class YtDlpRetryPolicy
{
    internal static int? RetryDelaySeconds(int attempt,bool canResumeLateTransfer)=>
        attempt>=0 && attempt<DownloadRetryPolicy.RetryCount(canResumeLateTransfer)?Math.Min(60,5<<attempt):null;
}
