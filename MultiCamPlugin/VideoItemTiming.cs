using System.Reflection;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Items;
using YukkuriMovieMaker.Project.Items;

namespace MultiCamPlugin;

/// <summary>Uses YMM4's source-time calculation for animated playback rates.</summary>
internal sealed class VideoItemTiming(VideoItem item)
{
    private static readonly MethodInfo CalculateSourceTimeMethod = typeof(VideoSource)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "CalculateSourceTime" && method.GetParameters().Length == 8);
    private static readonly PropertyInfo PlaybackRateMapProperty = typeof(VideoItem)
        .GetProperty("PlaybackRateMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? typeof(BaseItem).GetProperty("PlaybackRateMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new MissingMemberException("PlaybackRateMap");
    private static readonly PropertyInfo IsConstantProperty = PlaybackRateMapProperty.PropertyType
        .GetProperty("IsConstant", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new MissingMemberException("PlaybackRateMap.IsConstant");

    public VideoItem Item => item;
    public bool CanUseLargeAudioBlocks => IsConstantProperty.GetValue(PlaybackRateMapProperty.GetValue(item)) is true && !item.IsLooped;
    public string? OriginalFilePath => item.FilePath;

    public TimeSpan GetSourceTime(FrameTime itemPosition, FrameTime itemDuration, int fps)
        => GetSourceTime(itemPosition.Time, itemDuration.Frame, fps);

    public TimeSpan GetSourceTime(TimeSpan itemPosition, int itemDuration, int fps)
        => (TimeSpan)CalculateSourceTimeMethod.Invoke(null,
            [PlaybackRateMapProperty.GetValue(item), itemPosition, itemDuration, fps, item.ContentOffset, item.ContentLength, item.IsLooped, item.OriginalContentLength])!;
}
