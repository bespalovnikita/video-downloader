namespace VideoDownloader.Native;

internal static class YtDlpRetryPolicy
{
    internal const int MaxRetries=3;

    internal static int? RetryDelaySeconds(string diagnostic,int attempt)=>
        attempt is >=0 and <MaxRetries && YtDlpOutputParser.IsTransient(diagnostic)?5<<attempt:null;
}
