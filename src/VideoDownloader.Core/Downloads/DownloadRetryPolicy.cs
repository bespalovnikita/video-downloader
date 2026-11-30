namespace VideoDownloader.Native;

internal static class DownloadRetryPolicy
{
    internal const int LateProgressThreshold=80;
    private const int StandardRetries=3;
    private const int AdditionalLateRetries=10;

    internal static int RetryCount(bool canResumeLateTransfer)=>StandardRetries+(canResumeLateTransfer?AdditionalLateRetries:0);
}
