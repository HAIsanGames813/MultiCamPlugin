using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using System.Collections;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project.Items;

namespace MultiCamPlugin;

[AudioEffect("マルチカム音声", ["マルチカメラ"], [])]
public sealed class MultiCamAudioEffect : AudioEffectBase
{
    private ImmutableList<CameraSourceEntry> cameras = [];
    private VideoItemTiming? originalVideoTiming;
    // The audio effect may be hosted by a separate AudioItem. Keep the associated
    // video effect alive so its animated camera selector is available to the audio
    // processor for the full lifetime of this effect.
    private MultiCamEffect? linkedVideoEffect;
    private bool isRuntimeConfigured;

    public override string Label => "マルチカム音声";

    [Display(AutoGenerateField = false)]
    public ImmutableList<CameraSourceEntry> Cameras
    {
        get => cameras;
        set => Set(ref cameras, value, nameof(Cameras));
    }

    internal VideoItemTiming? OriginalVideoTiming => originalVideoTiming;
    internal MultiCamEffect? LinkedVideoEffect => linkedVideoEffect;
    internal ImmutableList<CameraSourceEntry> RuntimeVolumeCameras =>
        isRuntimeConfigured ? linkedVideoEffect?.Cameras ?? cameras : cameras;

    internal void ConfigureForRuntime(VideoItem item, MultiCamEffect videoEffect)
    {
        originalVideoTiming = new VideoItemTiming(item);
        linkedVideoEffect = videoEffect;
        isRuntimeConfigured = true;
        activeCamera = videoEffect.ActiveCamera;
    }
    internal void SetOriginalVideoItem(VideoItem item)
    {
        originalVideoTiming = new VideoItemTiming(item);
        var videoEffect = item.GetType().GetProperty("VideoEffects")?.GetValue(item) is IEnumerable effects
            ? effects.Cast<object>().OfType<MultiCamEffect>().FirstOrDefault()
            : null;
        LinkVideoEffect(videoEffect);
        OnPropertyChanged(nameof(Cameras));
    }

    internal void LinkVideoEffect(MultiCamEffect? videoEffect)
    {
        var current = linkedVideoEffect;
        if (!ReferenceEquals(current, videoEffect))
        {
            if (current is null && videoEffect is not null)
                UnSubscribeChildUndoRedoable(activeCamera);
            linkedVideoEffect = videoEffect;
            if (videoEffect is not null)
            {
                activeCamera = videoEffect.ActiveCamera;
                OnPropertyChanged(nameof(ActiveCamera));
            }
            else
            {
                ActiveCamera = new Animation(1, 1, 32);
            }
        }
        if (videoEffect is not null) SyncCamerasToVideoEffect(videoEffect);
    }

    private void SyncCamerasToVideoEffect(MultiCamEffect videoEffect)
    {
        var sourceCameras = videoEffect.Cameras;
        if (sourceCameras.Count == 0)
        {
            if (cameras.Count > 0) Cameras = [];
            return;
        }
        var oldCameras = cameras;
        var synchronized = sourceCameras.Select((source, index) =>
        {
            var old = oldCameras.FirstOrDefault(camera => camera.FilePath.Equals(source.FilePath, StringComparison.OrdinalIgnoreCase))
                ?? (index < oldCameras.Count ? oldCameras[index] : null);
            return new CameraSourceEntry
            {
                FilePath = source.FilePath,
                SelectionId = old?.SelectionId ?? Guid.NewGuid(),
                SyncOffset = source.SyncOffset,
                Volume = old?.Volume ?? source.Volume,
                AudioTrackIndex = source.AudioTrackIndex,
                AudioEffects = old?.AudioEffects ?? source.AudioEffects
            };
        }).ToImmutableList();
        if (cameras.Select(camera => camera.FilePath).SequenceEqual(synchronized.Select(camera => camera.FilePath), StringComparer.OrdinalIgnoreCase) &&
            cameras.Select(camera => camera.SyncOffset).SequenceEqual(synchronized.Select(camera => camera.SyncOffset)) &&
            cameras.Select(camera => camera.AudioTrackIndex).SequenceEqual(synchronized.Select(camera => camera.AudioTrackIndex))) return;
        Cameras = synchronized;
    }

    internal Animation GetCameraVolume(int index)
    {
        return index >= 0 && index < Cameras.Count ? Cameras[index].Volume : new Animation(100, 0, 10000);
    }

    internal void SetCameraVolume(int index, Animation value)
    {
        if (index < 0 || index >= Cameras.Count) return;
        Cameras = Cameras.SetItem(index, new CameraSourceEntry
        {
            FilePath = Cameras[index].FilePath,
            SelectionId = Cameras[index].SelectionId,
            SyncOffset = Cameras[index].SyncOffset,
            Volume = value,
            AudioTrackIndex = Cameras[index].AudioTrackIndex,
            AudioEffects = Cameras[index].AudioEffects
        });
    }

    [Display(AutoGenerateField = false)]
    public Animation ActiveCamera { get => activeCamera; private set => Set(ref activeCamera, value); }
    private Animation activeCamera = new(1, 1, 32);

    public override IAudioEffectProcessor CreateAudioEffect(TimeSpan duration) => new MultiCamAudioEffectProcessor(this, duration, 30);

#if NET11_0_OR_GREATER
    public override IAudioEffectProcessor CreateAudioEffect(TimeSpan duration, int fps) =>
        new MultiCamAudioEffectProcessor(this, duration, fps);
#endif

    public override IEnumerable<string> CreateExoAudioFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];

    protected override IEnumerable<IAnimatable> GetAnimatables() => LinkedVideoEffect is null
        ? [ActiveCamera, .. Cameras.Cast<IAnimatable>()]
        : [.. Cameras.Cast<IAnimatable>()];
}
