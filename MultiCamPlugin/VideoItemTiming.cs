using System.Reflection;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Items;
using YukkuriMovieMaker.Project.Items;

namespace MultiCamPlugin;

/// <summary>Uses the same source-time calculation as a standard YMM4 video item.</summary>
internal sealed class VideoItemTiming(VideoItem item)
{
    public VideoItem Item => item;
    private static readonly PropertyInfo? PlaybackRateMapProperty =
        typeof(VideoItem).GetProperty("PlaybackRateMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? typeof(BaseItem).GetProperty("PlaybackRateMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly MethodInfo? CalculateSourceTimeMethod = typeof(VideoSource)
        .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        .FirstOrDefault(method => method.Name == "CalculateSourceTime" && method.GetParameters().Length == 8);
    private static readonly PropertyInfo? PlaybackRateMapIsConstantProperty = PlaybackRateMapProperty is null
        ? null
        : PlaybackRateMapProperty.PropertyType.GetProperty("IsConstant", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private readonly bool hasConstantPlaybackRate =
        PlaybackRateMapProperty?.GetValue(item) is { } map &&
        PlaybackRateMapIsConstantProperty?.GetValue(map) is true;

    public bool CanUseLargeAudioBlocks => hasConstantPlaybackRate && !item.IsLooped;

    public TimeSpan GetSourceTime(FrameTime itemPosition, FrameTime itemDuration, int fps)
        => GetSourceTime(itemPosition.Time, itemDuration.Frame, fps);

    public TimeSpan GetSourceTime(TimeSpan itemPosition, int itemDuration, int fps)
    {
        var playbackRateMap = PlaybackRateMapProperty?.GetValue(item);
        if (playbackRateMap is not null && CalculateSourceTimeMethod is not null)
        {
            try
            {
                object?[] args =
                [playbackRateMap, itemPosition, itemDuration, fps, item.ContentOffset, item.ContentLength, item.IsLooped, item.OriginalContentLength];
                if (CalculateSourceTimeMethod.Invoke(null, args) is TimeSpan sourceTime) return sourceTime;
            }
            catch (TargetInvocationException) { }
            catch (ArgumentException) { }
        }

        // YMM4 net10 uses a constant PlaybackRate; mirror VideoSource.Update from that API.
        var rateProperty = item.GetType().GetProperty("PlaybackRate2", BindingFlags.Public | BindingFlags.Instance)
            ?? typeof(BaseItem).GetProperty("PlaybackRate2", BindingFlags.Public | BindingFlags.Instance);
        var playbackRateAnimation = rateProperty?.GetValue(item);
        var frame = (int)Math.Round(itemPosition.TotalSeconds * fps, MidpointRounding.AwayFromZero);
        var rateAtFrame = playbackRateAnimation?.GetType().GetMethod("GetValue", [typeof(long), typeof(long), typeof(int)])
            ?.Invoke(playbackRateAnimation, [(long)frame, (long)itemDuration, fps]);
        var firstValue = rateAtFrame
            ?? playbackRateAnimation?.GetType().GetMethod("GetFirstValue", Type.EmptyTypes)?.Invoke(playbackRateAnimation, null)
            ?? playbackRateAnimation?.GetType().GetProperty("DefaultValue")?.GetValue(playbackRateAnimation);
        double? rate = firstValue is null ? null : Convert.ToDouble(firstValue);
        rate ??= Convert.ToDouble(item.GetType().GetProperty("PlaybackRate")?.GetValue(item) ?? 100d);
        var time = itemPosition;
        if (rate == 100)
            time += item.ContentOffset;
        else if (rate == 0)
            time = item.ContentOffset;
        else if (rate > 0)
            time = TimeSpan.FromTicks((long)(itemPosition.Ticks * rate / 100d)) + item.ContentOffset;
        else
            time = item.ContentLength + TimeSpan.FromTicks((long)(itemPosition.Ticks * rate / 100d)) - item.ContentOffset;

        if (item.IsLooped && item.OriginalContentLength > TimeSpan.Zero)
            time = TimeSpan.FromTicks(time.Ticks % item.OriginalContentLength.Ticks);
        return time;
    }

    public string? OriginalFilePath => item.FilePath;
}
