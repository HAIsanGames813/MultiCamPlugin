using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Plugin;
using System.IO;
using Newtonsoft.Json;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Plugin.Transition;
using YukkuriMovieMaker.Transition;
using YukkuriMovieMaker.Settings;

namespace MultiCamPlugin;

[VideoEffect("マルチカム", ["マルチカメラ"], [])]
public sealed class MultiCamEffect : VideoEffectBase
{
    static MultiCamEffect() => MultiCamAudioRoutingHarmony.Install();

    private static readonly Type defaultTransitionType = PluginLoader.GetPrimaryPluginType<ITransitionPlugin>();
    private WeakReference<MultiCamAudioEffect>? linkedAudioEffect;
    private VideoItem? observedVideoItem;
    private bool suppressAudioEffectLink;

    public override string Label => "マルチカム";

    [Display(GroupName = "マルチカム", Name = "カメラ映像", Description = "映像を追加・削除します。カメラ一覧で選ぶと、下の編集対象も切り替わります。")]
    [CameraListEditor]
    public ImmutableList<CameraSourceEntry> Cameras
    {
        get => cameras;
        set
        {
            if (Set(ref cameras, value, nameof(Cameras), nameof(SyncOffset), nameof(X), nameof(Y), nameof(Rotation), nameof(Scale), nameof(Opacity), nameof(CameraAudioVolume), nameof(CameraAudioTrackIndex), nameof(CameraEffects), nameof(CameraAudioEffects)) && !suppressAudioEffectLink)
                LinkAudioEffects();
        }
    }
    private ImmutableList<CameraSourceEntry> cameras = [];
    private VideoItemTiming? originalVideoTiming;
    private int incomingCutBefore = -1;
    private int incomingCutAfter = -1;

    private int selectedCameraIndex;
    internal void SelectCamera(int index)
    {
        selectedCameraIndex = Cameras.Count == 0 ? 0 : Math.Clamp(index, 0, Cameras.Count - 1);
        OnPropertyChanged(nameof(SyncOffset));
        OnPropertyChanged(nameof(CameraFilePath));
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(Rotation));
        OnPropertyChanged(nameof(Scale));
        OnPropertyChanged(nameof(Opacity));
        OnPropertyChanged(nameof(CameraAudioVolume));
        OnPropertyChanged(nameof(CameraAudioTrackIndex));
        OnPropertyChanged(nameof(CameraEffects));
        OnPropertyChanged(nameof(CameraAudioEffects));
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "同期ずれ", Order = 235)]
    [YukkuriMovieMaker.Commons.TimeSpanRange("-41.15:59:59.99", "41.15:59:59.99")]
    [YukkuriMovieMaker.Commons.TimeSpanDefaultValue]
    [TimeSpanEditor(DefaultMin = "-00:00:10.00", DefaultMax = "00:00:10.00")]
    public TimeSpan SyncOffset
    {
        get => SelectedCamera?.SyncOffset ?? TimeSpan.Zero;
        set => UpdateSelectedCamera(camera => camera.SyncOffset = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "映像ファイル", Order = 200)]
    [FileSelector(FileGroupType.VideoItem, ShowThumbnail = true)]
    public string CameraFilePath
    {
        get => SelectedCamera?.FilePath ?? string.Empty;
        set => UpdateSelectedCamera(camera => camera.FilePath = value ?? string.Empty);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "X", Order = 100)]
    [AnimationSlider("F0", "px", -500, 500)]
    public Animation X
    {
        get => SelectedCamera?.X ?? new Animation(0, -100000, 100000);
        set => UpdateSelectedCamera(camera => camera.X = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "Y", Order = 110)]
    [AnimationSlider("F0", "px", -500, 500)]
    public Animation Y
    {
        get => SelectedCamera?.Y ?? new Animation(0, -100000, 100000);
        set => UpdateSelectedCamera(camera => camera.Y = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "回転角", Order = 140)]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation Rotation
    {
        get => SelectedCamera?.Rotation ?? new Animation(0, -100000, 100000);
        set => UpdateSelectedCamera(camera => camera.Rotation = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "拡大率", Order = 130)]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Scale
    {
        get => SelectedCamera?.Scale ?? new Animation(100, 0, 100000);
        set => UpdateSelectedCamera(camera => camera.Scale = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "不透明度", Order = 120)]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Opacity
    {
        get => SelectedCamera?.Opacity ?? new Animation(100, 0, 100);
        set => UpdateSelectedCamera(camera => camera.Opacity = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "音量", Order = 210)]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation CameraAudioVolume
    {
        get => SelectedCamera?.Volume ?? new Animation(100, 0, 10000);
        set
        {
            UpdateSelectedCamera(camera => camera.Volume = value);
            LinkedAudioEffect?.SetCameraVolume(selectedCameraIndex, value);
        }
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "音声トラック", Order = 207)]
    [TextBoxSlider("F0", "", 0, 3)]
    [System.ComponentModel.DataAnnotations.Range(0, 100000)]
    [System.ComponentModel.DefaultValue(0)]
    public int CameraAudioTrackIndex
    {
        get => SelectedCamera?.AudioTrackIndex ?? 0;
        set => UpdateSelectedCamera(camera => camera.AudioTrackIndex = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "映像エフェクト", Order = 250)]
    [VideoEffectSelector]
    public ImmutableList<IVideoEffect> CameraEffects
    {
        get => SelectedCamera?.Effects ?? ImmutableList<IVideoEffect>.Empty;
        set => UpdateSelectedCamera(camera => camera.Effects = value);
    }

    [JsonIgnore]
    [Display(GroupName = "カメラ設定", Name = "音声エフェクト", Order = 260)]
    [YukkuriMovieMaker.Controls.AudioEffectSelector]
    public ImmutableList<IAudioEffect> CameraAudioEffects
    {
        get => SelectedCamera?.AudioEffects ?? ImmutableList<IAudioEffect>.Empty;
        set => UpdateSelectedCamera(camera => camera.AudioEffects = value);
    }

    [Display(GroupName = "マルチカム", Name = "選択中カメラ", Description = "1カメは動画アイテム本体、2カメ以降は一覧に追加した映像です。")]
    [AnimationSlider("F0", "カメ", 1, 4)]
    public Animation ActiveCamera { get; } = new(1, 1, 32);

    [Display(GroupName = "切替", Name = "切替効果", Description = "YMM4の場面切替と同じ種類の効果をカメラ切替に使います。")]
    [TransitionPluginSelector]
    public Type TransitionType
    {
        get => transitionType;
        set
        {
            if (Set(ref transitionType, value))
                TransitionParameter = TransitionFactory.GetPlugin(value).CreateTransitionParameter();
        }
    }
    private Type transitionType = defaultTransitionType;

    [Display(GroupName = "切替", AutoGenerateField = true)]
    public ITransitionParameter TransitionParameter { get => transitionParameter; private set => Set(ref transitionParameter, value); }
    private ITransitionParameter transitionParameter = TransitionFactory.GetPlugin(defaultTransitionType).CreateTransitionParameter();

    [Display(GroupName = "切替", Name = "切替時間", Description = "カメラ切替にかける時間です。")]
    [AnimationSlider("F1", "秒", 0, 1)]
    public Animation TransitionDuration { get; } = new(0, 0, 10);

    internal VideoItemTiming? OriginalVideoTiming => originalVideoTiming;
    internal bool TryGetIncomingCut(out int before, out int after)
    {
        before = incomingCutBefore;
        after = incomingCutAfter;
        return before >= 0 && after >= 0 && before != after;
    }

    internal void SetIncomingCut(int before, int after)
    {
        incomingCutBefore = before;
        incomingCutAfter = after;
    }

    internal void SetOriginalVideoItem(VideoItem item)
    {
        if (!ReferenceEquals(observedVideoItem, item))
        {
            if (observedVideoItem is not null)
                observedVideoItem.PropertyChanged -= OriginalVideoItem_PropertyChanged;
            observedVideoItem = item;
            observedVideoItem.PropertyChanged += OriginalVideoItem_PropertyChanged;
        }
        PrepareAudioRouting(item);
        LinkAudioEffects();
    }

    internal void PrepareAudioRouting(VideoItem item)
    {
        originalVideoTiming = new VideoItemTiming(item);
        var originalIndex = Cameras.FindIndex(camera => camera.FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase));
        if (originalIndex < 0) return;
        suppressAudioEffectLink = true;
        try { Cameras = Cameras.RemoveAt(originalIndex); }
        finally { suppressAudioEffectLink = false; }
    }

    // Called by the audio worker through Harmony. Only publish an immutable timing
    // snapshot here; never mutate the UI-bound effect collection from that thread.
    internal void SetAudioRoutingTiming(VideoItem item) => originalVideoTiming = new VideoItemTiming(item);

    private void OriginalVideoItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is VideoItem item && e.PropertyName == nameof(VideoItem.VideoEffects) && !item.VideoEffects.Contains(this))
        {
            item.PropertyChanged -= OriginalVideoItem_PropertyChanged;
            observedVideoItem = null;
            originalVideoTiming = null;
            linkedAudioEffect = null;
            return;
        }
        if (e.PropertyName is null or nameof(VideoItem.AudioEffects) or nameof(VideoItem.VideoEffects))
            LinkAudioEffects();
    }

    private void LinkAudioEffects()
    {
        if (originalVideoTiming?.Item.GetType().GetProperty("AudioEffects")?.GetValue(originalVideoTiming.Item) is not System.Collections.IEnumerable audioEffects)
        {
            linkedAudioEffect = null;
            return;
        }
        var effects = audioEffects.Cast<object>().OfType<MultiCamAudioEffect>().ToArray();
        linkedAudioEffect = effects.FirstOrDefault() is { } first ? new WeakReference<MultiCamAudioEffect>(first) : null;
        foreach (var audioEffect in effects)
            audioEffect.LinkVideoEffect(this);
    }

    private MultiCamAudioEffect? LinkedAudioEffect => linkedAudioEffect is not null && linkedAudioEffect.TryGetTarget(out var target) ? target : null;

    private CameraSourceEntry? SelectedCamera
    {
        get
        {
            var index = selectedCameraIndex;
            return index >= 0 && index < Cameras.Count ? Cameras[index] : null;
        }
    }

    private void UpdateSelectedCamera(Action<CameraSourceEntry> update)
    {
        var index = selectedCameraIndex;
        if (index < 0 || index >= Cameras.Count) return;
        var camera = Cameras[index];
        update(camera);
        Cameras = Cameras.SetItem(index, camera);
    }

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) =>
        new MultiCamEffectProcessor(devices, this);

    public override IEnumerable<string> GetFiles() => Cameras
        .SelectMany(camera => new[] { camera.FilePath }
            .Concat(camera.Effects.OfType<IFileItem>().SelectMany(item => item.GetFiles()))
            .Concat(camera.AudioEffects.OfType<IFileItem>().SelectMany(item => item.GetFiles())))
        .Where(File.Exists);

    public override void ReplaceFile(string from, string to)
    {
        foreach (var camera in Cameras)
            foreach (var nested in camera.Effects.OfType<IFileItem>())
                nested.ReplaceFile(from, to);
        Cameras = Cameras.Select(camera => camera.FilePath.Equals(from, StringComparison.OrdinalIgnoreCase)
            ? new CameraSourceEntry
            {
                FilePath = to,
                SelectionId = camera.SelectionId,
                SyncOffset = camera.SyncOffset,
                X = camera.X,
                Y = camera.Y,
                Rotation = camera.Rotation,
                Scale = camera.Scale,
                Opacity = camera.Opacity,
                Volume = camera.Volume,
                AudioTrackIndex = camera.AudioTrackIndex,
                Effects = camera.Effects,
                AudioEffects = camera.AudioEffects
            }
            : camera).ToImmutableList();
    }

    protected override IEnumerable<IAnimatable> GetAnimatables() => [ActiveCamera, TransitionDuration, TransitionParameter, .. Cameras.Cast<IAnimatable>()];
}
