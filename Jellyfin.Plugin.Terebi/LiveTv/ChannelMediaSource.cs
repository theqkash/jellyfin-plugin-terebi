using Jellyfin.Plugin.Terebi.Channels;
using Jellyfin.Plugin.Terebi.Health;
using MediaBrowser.Controller;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Terebi.LiveTv;

/// <summary>The media source of a folder-tree channel entry, shared by the channel and the item sync.</summary>
public sealed class ChannelMediaSource
{
    private readonly HealthChecker _health;
    private readonly IServerApplicationHost _appHost;
    private readonly Streaming.StreamManager _streams;

    public ChannelMediaSource(HealthChecker health, IServerApplicationHost appHost, Streaming.StreamManager streams)
    {
        _health = health;
        _appHost = appHost;
        _streams = streams;
    }

    private string LocalBase() => _appHost.GetApiUrlForLocalAccess(System.Net.IPAddress.Loopback, false);

    // What the stream that will most likely play (the first candidate already seen) said about its video.
    public bool IsInterlaced(LogicalChannel c) =>
        _streams.Candidates(c).Select(x => _health.Get(x.Stream.Ref).Interlaced).FirstOrDefault(v => v is not null) == true;

    /// <summary>Media source pointing at Terebi's own restream endpoint (server-local URL, ffmpeg reads it).</summary>
    public MediaSourceInfo Build(LogicalChannel c)
    {
        var key = Plugin.Instance?.Configuration.StreamKey ?? string.Empty;
        var path = $"{LocalBase()}/Terebi/Stream/{c.Id:N}.ts?key={Uri.EscapeDataString(key)}";
        return new MediaSourceInfo
        {
            // Must not parse as a GUID: Jellyfin drops GUID-shaped source ids it cannot resolve to an item.
            Id = "terebi-" + c.Id.ToString("N"),
            Name = c.Name,
            Path = path,
            Protocol = MediaProtocol.Http,
            Container = "ts",
            IsInfiniteStream = true,
            IsRemote = true,
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = true,
            RequiresOpening = false,
            IgnoreDts = true,
            IgnoreIndex = true,
            AnalyzeDurationMs = 3000,
            // Placeholder streams: tells Jellyfin the source is video+audio without a probe; ffmpeg fills in the rest.
            MediaStreams =
            [
                // IsInterlaced only for channels seen interlaced: Jellyfin then deinterlaces while transcoding (Apple's
                // player refuses interlaced HEVC), while progressive channels can still be direct streamed by browsers.
                new MediaStream { Type = MediaStreamType.Video, Index = -1, IsInterlaced = IsInterlaced(c) },
                new MediaStream { Type = MediaStreamType.Audio, Index = -1 },
            ],
        };
    }
}
