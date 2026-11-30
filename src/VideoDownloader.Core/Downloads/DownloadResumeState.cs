using System.Text.Json.Serialization;

namespace VideoDownloader.Native;

// Only the download plan is retained. UI layout, clipboard/schedule settings,
// secret cookie contents and resolved media URLs never belong to this record.
public sealed record DownloadResumePlan
{
    public string OutputRoot { get; init; }="";
    public string Quality { get; init; }="Best";
    public string Codec { get; init; }="Auto";
    public string Container { get; init; }="Auto";
    public string RateLimit { get; init; }="Unlimited";
    public int FragmentCount { get; init; }=4;
    // Keep the serialized hash of plans written by older versions.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseHttpChunks { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreferAria2c { get; init; }
    public string FilenameTemplate { get; init; }="%(title)s [%(id)s].%(ext)s";
    public string Cookies { get; init; }="";
    public string SubtitleLangs { get; init; }="ru.*,en.*";
    public string AudioTrack { get; init; }="Default";
    public string AudioLanguages { get; init; }="ru";
    public bool WriteSubs { get; init; }
    public bool AutoSubs { get; init; }
    public bool EmbedSubs { get; init; }
    public bool EmbedThumbnail { get; init; }
    public bool EmbedMetadata { get; init; }=true;
    public bool EmbedChapters { get; init; }=true;
    public bool Sponsor { get; init; }
    public bool AudioOnly { get; init; }

    public DownloadOptions ToOptions()=>new()
    {
        Output=OutputRoot,Quality=Quality,Codec=Codec,Container=Container,RateLimit=RateLimit,
        Fragments=FragmentCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
        UseHttpChunks=UseHttpChunks,PreferAria2c=PreferAria2c,
        FilenameTemplate=FilenameTemplate,Cookies=Cookies,SubtitleLangs=SubtitleLangs,
        AudioTrack=AudioTrack,AudioLanguages=AudioLanguages,WriteSubs=WriteSubs,AutoSubs=AutoSubs,
        EmbedSubs=EmbedSubs,EmbedThumbnail=EmbedThumbnail,EmbedMetadata=EmbedMetadata,
        EmbedChapters=EmbedChapters,Sponsor=Sponsor,AudioOnly=AudioOnly
    };
    internal static DownloadResumePlan Capture(DownloadOptions options,string root)=>new()
    {
        OutputRoot=root,Quality=options.Quality,Codec=options.Codec,Container=options.Container,
        RateLimit=options.RateLimit,FragmentCount=options.FragmentCount,FilenameTemplate=options.FilenameTemplate,
        UseHttpChunks=options.UseHttpChunks,PreferAria2c=options.PreferAria2c,
        Cookies=options.Cookies,SubtitleLangs=options.SubtitleLangs,AudioTrack=options.AudioTrack,
        AudioLanguages=options.AudioLanguages,WriteSubs=options.WriteSubs,AutoSubs=options.AutoSubs,
        EmbedSubs=options.EmbedSubs,EmbedThumbnail=options.EmbedThumbnail,EmbedMetadata=options.EmbedMetadata,
        EmbedChapters=options.EmbedChapters,Sponsor=options.Sponsor,AudioOnly=options.AudioOnly
    };
}

public sealed record DownloadResumeState
{
    public int Version { get; init; }=1;
    public string Token { get; init; }="";
    public string Identity { get; init; }="";
    public DownloadResumePlan Plan { get; init; }=new();
    public DownloadSelection? Selection { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool RetainedAfterFailure { get; init; }
    // Hashes of component IDs, never extractor values or URLs. Immutable
    // replacement keeps checkpoint serialization independent from pipe reads.
    public IReadOnlyDictionary<string,long> ComponentBytes { get; init; }=new Dictionary<string,long>();
}
