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
using MultiCamPlugin.EmbeddedScreenSplit;

namespace MultiCamPlugin;

[VideoEffect("マルチカム", ["マルチカメラ"], [])]
public sealed class MultiCamEffect : VideoEffectBase
{
    static MultiCamEffect() => MultiCamAudioRoutingHarmony.Install();

    private static readonly Type defaultTransitionType = PluginLoader.GetPrimaryPluginType<ITransitionPlugin>();
    private WeakReference<MultiCamAudioEffect>? linkedAudioEffect;
    private VideoItem? observedVideoItem;
    private bool suppressAudioEffectLink;
    private MultiCamDisplayMode displayMode;
    internal event EventHandler? SelectedCameraChanged;
    private CameraSourceEntry originalCameraSettings = new();
    private ImmutableList<MultiScreenPlacementEntry> multiScreenPlacements = [];
    private int selectedPlacementIndex = -1;

    public override string Label => "マルチカム";

    [Display(GroupName = "マルチカム", Name = "カメラ映像", Order = 0, Description = "映像を追加・削除します。カメラ一覧で選ぶと、下の編集対象も切り替わります。")]
    [CameraListEditor]
    public ImmutableList<CameraSourceEntry> Cameras
    {
        get => cameras;
        set
        {
            value = EnsureCameraVolumesAreIndependent(value);
            if (Set(ref cameras, value, nameof(Cameras), nameof(SyncOffset), nameof(X), nameof(Y), nameof(Rotation), nameof(Scale), nameof(Opacity), nameof(SelectedCameraVolume), nameof(CameraAudioTrackIndex), nameof(CameraEffects), nameof(CameraAudioEffects)) && !suppressAudioEffectLink)
                LinkAudioEffects();
        }
    }
    private ImmutableList<CameraSourceEntry> cameras = [];

    [JsonProperty("OriginalCameraSettings")]
    [Display(AutoGenerateField = false)]
    public CameraSourceEntry OriginalCameraSettings
    {
        get => originalCameraSettings;
        set => Set(ref originalCameraSettings, value ?? new CameraSourceEntry(), nameof(OriginalCameraSettings));
    }

    [Display(GroupName = "マルチカム", Name = "表示", Order = 10, Description = "1画面ではカメラを選択して表示し、画面分割では分割枠に入るカメラを同時に表示・再生します。", AutoGenerateField = true)]
    [EnumComboBox]
    public MultiCamDisplayMode DisplayMode
    {
        get => displayMode;
        set
        {
            Set(ref displayMode, value, nameof(DisplayMode), nameof(UseScreenSplit), nameof(ActiveCamera), nameof(GroupSplitSettings), nameof(MultiScreenPlacements),
                nameof(CameraFilePath), nameof(SyncOffset), nameof(X), nameof(Y), nameof(Rotation), nameof(Scale), nameof(Opacity),
                nameof(SelectedCameraVolume), nameof(CameraAudioTrackIndex), nameof(CameraEffects), nameof(CameraAudioEffects), nameof(SelectedPlacementX), nameof(SelectedPlacementY), nameof(SelectedPlacementRotation), nameof(SelectedPlacementScale), nameof(SelectedPlacementOpacity), nameof(SelectedPlacementEffects), nameof(SelectedPlacementAudioEffects));
        }
    }

    // Keep reading projects saved with the previous toggle property name.
    [JsonProperty("UseScreenSplit")]
    [Display(AutoGenerateField = false)]
    public bool UseScreenSplit
    {
        get => DisplayMode == MultiCamDisplayMode.ScreenSplit;
        set => DisplayMode = value ? MultiCamDisplayMode.ScreenSplit : MultiCamDisplayMode.SingleScreen;
    }
    public bool ShouldSerializeUseScreenSplit() => false;

    private VideoItemTiming? originalVideoTiming;
    private int incomingCutBefore = -1;
    private int incomingCutAfter = -1;

    private int selectedCameraIndex = -1;
    private int[] selectedCameraIndices = [];
    private bool hasCameraSelection;
    internal event EventHandler? SelectedPlacementChanged;
    private int[] selectedPlacementIndices = [];
    internal void SelectCamera(int index)
    {
        SelectCameras([index]);
    }

    internal void SelectCameras(IEnumerable<int> indices)
    {
        var nextIndices = indices
            .Where(index => index < 0 || index < Cameras.Count)
            .Select(index => index < 0 ? -1 : index)
            .Distinct().ToArray();
        if (selectedCameraIndices.SequenceEqual(nextIndices)) return;
        selectedCameraIndices = nextIndices;
        hasCameraSelection = selectedCameraIndices.Length > 0;
        selectedCameraIndex = selectedCameraIndices.FirstOrDefault(-1);
        OriginalCameraSettings.SetCameraNumber(1);
        OnPropertyChanged(nameof(SyncOffset));
        OnPropertyChanged(nameof(CameraFilePath));
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(Rotation));
        OnPropertyChanged(nameof(Scale));
        OnPropertyChanged(nameof(Opacity));
        OnPropertyChanged(nameof(SelectedCameraVolume));
        OnPropertyChanged(nameof(CameraAudioTrackIndex));
        OnPropertyChanged(nameof(CameraEffects));
        OnPropertyChanged(nameof(CameraAudioEffects));
        OnPropertyChanged(nameof(DisplayMode));
        SelectedCameraChanged?.Invoke(this, EventArgs.Empty);
    }
    internal bool HasSelectedCamera => hasCameraSelection;
    internal bool HasSelectedPlacement => selectedPlacementIndices.Length > 0;
    internal IReadOnlyList<int> SelectedCameraIndices => selectedCameraIndices;
    internal IReadOnlyList<int> SelectedPlacementIndices => selectedPlacementIndices;

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "同期ずれ", 235)]
    [YukkuriMovieMaker.Commons.TimeSpanRange("-41.15:59:59.99", "41.15:59:59.99")]
    [YukkuriMovieMaker.Commons.TimeSpanDefaultValue]
    [TimeSpanEditor(DefaultMin = "-00:00:10.00", DefaultMax = "00:00:10.00")]
    public TimeSpan SyncOffset
    {
        get => !hasCameraSelection ? TimeSpan.Zero : selectedCameraIndex < 0
            ? OriginalVideoTiming?.Item.ContentOffset ?? TimeSpan.Zero
            : SelectedCamera?.SyncOffset ?? TimeSpan.Zero;
        set
        {
            UpdateSelectedCamera(camera => camera.SyncOffset = value);
            if (selectedCameraIndices.Contains(-1) && OriginalVideoTiming is { } timing)
                timing.Item.ContentOffset = value;
        }
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "映像ファイル", 200)]
    [FileSelector(FileGroupType.VideoItem, ShowThumbnail = true)]
    public string CameraFilePath
    {
        get => !hasCameraSelection ? string.Empty : selectedCameraIndex < 0 ? OriginalVideoTiming?.Item.FilePath ?? OriginalCameraSettings.FilePath : SelectedCamera?.FilePath ?? string.Empty;
        set
        {
            value ??= string.Empty;
            UpdateSelectedCamera(camera => camera.FilePath = value);
            if (selectedCameraIndices.Contains(-1) && OriginalVideoTiming is { } timing)
                timing.Item.FilePath = value;
        }
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "X", 100)]
    [SelectedCameraAnimationSlider("F0", "px", -500, 500)]
    public Animation X
    {
        get => SelectedCamera?.X ?? new Animation(0, -100000, 100000);
        set => UpdateSelectedCamera(camera => camera.X = CameraSourceEntry.CopyAnimation(value));
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "Y", 110)]
    [SelectedCameraAnimationSlider("F0", "px", -500, 500)]
    public Animation Y
    {
        get => SelectedCamera?.Y ?? new Animation(0, -100000, 100000);
        set => UpdateSelectedCamera(camera => camera.Y = CameraSourceEntry.CopyAnimation(value));
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "回転角", 140)]
    [SelectedCameraAnimationSlider("F1", "°", -360, 360)]
    public Animation Rotation
    {
        get => SelectedCamera?.Rotation ?? new Animation(0, -100000, 100000);
        set => UpdateSelectedCamera(camera => camera.Rotation = CameraSourceEntry.CopyAnimation(value));
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "拡大率", 130)]
    [SelectedCameraAnimationSlider("F1", "%", 0, 100)]
    public Animation Scale
    {
        get => SelectedCamera?.Scale ?? new Animation(100, 0, 100000);
        set => UpdateSelectedCamera(camera => camera.Scale = CameraSourceEntry.CopyAnimation(value));
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "不透明度", 120)]
    [SelectedCameraAnimationSlider("F1", "%", 0, 100)]
    public Animation Opacity
    {
        get => SelectedCamera?.Opacity ?? new Animation(100, 0, 100);
        set => UpdateSelectedCamera(camera => camera.Opacity = CameraSourceEntry.CopyAnimation(value));
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "音量", 210)]
    [SelectedCameraVolumeSlider]
    public Animation SelectedCameraVolume
    {
        get => SelectedCamera?.CameraVolume ?? new Animation(100, 0, 10000);
        set => UpdateSelectedCamera(camera => camera.CameraVolume = CameraSourceEntry.CopyAnimation(value));
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定", "音声トラック", 207)]
    [TextBoxSlider("F0", "", 0, 3)]
    [System.ComponentModel.DataAnnotations.Range(0, 100000)]
    [System.ComponentModel.DefaultValue(0)]
    public int CameraAudioTrackIndex
    {
        get => !hasCameraSelection ? 0 : selectedCameraIndex < 0 ? OriginalVideoTiming?.Item.AudioTrackIndex ?? OriginalCameraSettings.AudioTrackIndex : SelectedCamera?.AudioTrackIndex ?? 0;
        set
        {
            UpdateSelectedCamera(camera => camera.AudioTrackIndex = value);
            if (selectedCameraIndices.Contains(-1) && OriginalVideoTiming is { } timing)
                timing.Item.AudioTrackIndex = value;
        }
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定/映像エフェクト", "", 250)]
    [SelectedCameraVideoEffectSelector]
    public ImmutableList<IVideoEffect> CameraEffects
    {
        get => SelectedCamera?.Effects ?? ImmutableList<IVideoEffect>.Empty;
        set
        {
            if (!CanEditSelectedCameraEffectLists(camera => camera.Effects)) return;
            UpdateSelectedCamera(camera => camera.Effects = CameraSourceEntry.CopyEffects(value));
        }
    }

    [JsonIgnore]
    [MultiCamModeDisplay("camera", "カメラ設定/音声エフェクト", "", 260)]
    [SelectedCameraAudioEffectSelector]
    public ImmutableList<IAudioEffect> CameraAudioEffects
    {
        get => SelectedCamera?.AudioEffects ?? ImmutableList<IAudioEffect>.Empty;
        set
        {
            if (!CanEditSelectedCameraEffectLists(camera => camera.AudioEffects)) return;
            UpdateSelectedCamera(camera => camera.AudioEffects = CameraSourceEntry.CopyEffects(value));
        }
    }

    [MultiCamModeDisplay("split", "マルチカム", "", 400)]
    [EmbeddedScreenSplitSettingsEditor]
    public ExtendedScreenSplitEffect GroupSplitSettings { get; } = new();

    [MultiCamModeDisplay("single", "マルチカム", "カメラ", 20, "1カメは動画アイテム本体、2カメ以降は一覧に追加した映像です。")]
    [AnimationSlider("F0", "カメ", 1, 4)]
    public Animation ActiveCamera { get; } = new(1, 1, 32);

    [JsonProperty("MultiScreenPlacements")]
    [MultiCamModeDisplay("multi", "複数画面", "", 400)]
    [MultiScreenPlacementListEditor]
    public ImmutableList<MultiScreenPlacementEntry> MultiScreenPlacements
    {
        get => multiScreenPlacements;
        set => Set(ref multiScreenPlacements, value ?? [], nameof(MultiScreenPlacements), nameof(SelectedPlacementX), nameof(SelectedPlacementY), nameof(SelectedPlacementRotation), nameof(SelectedPlacementScale), nameof(SelectedPlacementOpacity), nameof(SelectedPlacementEffects), nameof(SelectedPlacementAudioEffects));
    }

    internal void SelectPlacement(int index)
    {
        SelectPlacements(index >= 0 ? [index] : []);
    }

    internal void SelectPlacements(IEnumerable<int> indices)
    {
        var nextIndices = indices.Where(index => index >= 0 && index < MultiScreenPlacements.Count).Distinct().ToArray();
        if (selectedPlacementIndices.SequenceEqual(nextIndices)) return;
        selectedPlacementIndices = nextIndices;
        selectedPlacementIndex = selectedPlacementIndices.FirstOrDefault(-1);
        OnPropertyChanged(nameof(SelectedPlacementX));
        OnPropertyChanged(nameof(SelectedPlacementY));
        OnPropertyChanged(nameof(SelectedPlacementRotation));
        OnPropertyChanged(nameof(SelectedPlacementScale));
        OnPropertyChanged(nameof(SelectedPlacementOpacity));
        OnPropertyChanged(nameof(SelectedPlacementEffects));
        OnPropertyChanged(nameof(SelectedPlacementAudioEffects));
        OnPropertyChanged(nameof(DisplayMode));
        SelectedPlacementChanged?.Invoke(this, EventArgs.Empty);
    }

    private MultiScreenPlacementEntry? SelectedPlacement =>
        selectedPlacementIndex >= 0 && selectedPlacementIndex < MultiScreenPlacements.Count ? MultiScreenPlacements[selectedPlacementIndex] : null;

    private void UpdateSelectedPlacement(Action<MultiScreenPlacementEntry> update)
    {
        var placements = MultiScreenPlacements;
        foreach (var index in selectedPlacementIndices)
        {
            if (index < 0 || index >= placements.Count) continue;
            var placement = placements[index];
            update(placement);
            placements = placements.SetItem(index, placement);
        }
        if (!ReferenceEquals(placements, MultiScreenPlacements)) MultiScreenPlacements = placements;
    }

    private bool CanEditSelectedCameraEffectLists<T>(Func<CameraSourceEntry, ImmutableList<T>> getEffects) where T : class
    {
        var lists = selectedCameraIndices
            .Select(index => index < 0 ? OriginalCameraSettings : index < Cameras.Count ? Cameras[index] : null)
            .Where(camera => camera is not null)
            .Select(camera => getEffects(camera!)).ToArray();
        return lists.Length <= 1 || lists.Skip(1).All(list => HaveSameEffectSlots(lists[0], list));
    }

    private bool CanEditSelectedPlacementEffectLists<T>(Func<MultiScreenPlacementEntry, ImmutableList<T>> getEffects) where T : class
    {
        var lists = selectedPlacementIndices
            .Where(index => index >= 0 && index < MultiScreenPlacements.Count)
            .Select(index => getEffects(MultiScreenPlacements[index])).ToArray();
        return lists.Length <= 1 || lists.Skip(1).All(list => HaveSameEffectSlots(lists[0], list));
    }

    private static bool HaveSameEffectSlots<T>(ImmutableList<T> left, ImmutableList<T> right) where T : class =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First.GetType() == pair.Second.GetType());

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定", "X", 420)]
    [SelectedPlacementAnimationSlider("F0", "px", -500, 500)]
    public Animation SelectedPlacementX { get => SelectedPlacement?.X ?? new Animation(0, -100000, 100000); set => UpdateSelectedPlacement(x => x.X = CameraSourceEntry.CopyAnimation(value)); }

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定", "Y", 430)]
    [SelectedPlacementAnimationSlider("F0", "px", -500, 500)]
    public Animation SelectedPlacementY { get => SelectedPlacement?.Y ?? new Animation(0, -100000, 100000); set => UpdateSelectedPlacement(x => x.Y = CameraSourceEntry.CopyAnimation(value)); }

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定", "回転角", 440)]
    [SelectedPlacementAnimationSlider("F1", "°", -360, 360)]
    public Animation SelectedPlacementRotation { get => SelectedPlacement?.Rotation ?? new Animation(0, -100000, 100000); set => UpdateSelectedPlacement(x => x.Rotation = CameraSourceEntry.CopyAnimation(value)); }

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定", "拡大率", 450)]
    [SelectedPlacementAnimationSlider("F1", "%", 0, 100)]
    public Animation SelectedPlacementScale { get => SelectedPlacement?.Scale ?? new Animation(100, 0, 100000); set => UpdateSelectedPlacement(x => x.Scale = CameraSourceEntry.CopyAnimation(value)); }

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定", "不透明度", 460)]
    [SelectedPlacementAnimationSlider("F1", "%", 0, 100)]
    public Animation SelectedPlacementOpacity { get => SelectedPlacement?.Opacity ?? new Animation(100, 0, 100); set => UpdateSelectedPlacement(x => x.Opacity = CameraSourceEntry.CopyAnimation(value)); }

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定/映像エフェクト", "", 470)]
    [SelectedPlacementVideoEffectSelector]
    public ImmutableList<IVideoEffect> SelectedPlacementEffects
    {
        get => SelectedPlacement?.Effects ?? ImmutableList<IVideoEffect>.Empty;
        set
        {
            if (!CanEditSelectedPlacementEffectLists(placement => placement.Effects)) return;
            UpdateSelectedPlacement(x => x.Effects = CameraSourceEntry.CopyEffects(value));
        }
    }

    [JsonIgnore]
    [MultiCamModeDisplay("placement", "配置設定/音声エフェクト", "", 480)]
    [SelectedPlacementAudioEffectSelector]
    public ImmutableList<IAudioEffect> SelectedPlacementAudioEffects
    {
        get => SelectedPlacement?.AudioEffects ?? ImmutableList<IAudioEffect>.Empty;
        set
        {
            if (!CanEditSelectedPlacementEffectLists(placement => placement.AudioEffects)) return;
            UpdateSelectedPlacement(x => x.AudioEffects = CameraSourceEntry.CopyEffects(value));
        }
    }

    [Display(GroupName = "切替", Name = "切替効果", Order = 710, Description = "YMM4の場面切替と同じ種類の効果をカメラ切替に使います。")]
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

    [Display(GroupName = "切替", AutoGenerateField = true, Order = 720)]
    public ITransitionParameter TransitionParameter { get => transitionParameter; private set => Set(ref transitionParameter, value); }
    private ITransitionParameter transitionParameter = TransitionFactory.GetPlugin(defaultTransitionType).CreateTransitionParameter();

    [Display(GroupName = "切替", Name = "切替時間", Order = 730, Description = "カメラ切替にかける時間です。")]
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
        OriginalCameraSettings.IsOriginal = true;
        OriginalCameraSettings.SetCameraNumber(1);
        OriginalCameraSettings.FilePath = item.FilePath ?? string.Empty;
        OriginalCameraSettings.AudioTrackIndex = item.AudioTrackIndex;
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
        if (sender is VideoItem sourceItem)
        {
            if (e.PropertyName is null or nameof(VideoItem.FilePath))
            {
                OriginalCameraSettings.FilePath = sourceItem.FilePath ?? string.Empty;
                OnPropertyChanged(nameof(CameraFilePath));
            }
            if (e.PropertyName is null or nameof(VideoItem.AudioTrackIndex))
            {
                OriginalCameraSettings.AudioTrackIndex = sourceItem.AudioTrackIndex;
                OnPropertyChanged(nameof(CameraAudioTrackIndex));
            }
            if (e.PropertyName is null or nameof(VideoItem.ContentOffset))
                OnPropertyChanged(nameof(SyncOffset));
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
            if (!hasCameraSelection) return null;
            var index = selectedCameraIndex;
            return index < 0 ? OriginalCameraSettings : index < Cameras.Count ? Cameras[index] : null;
        }
    }

    internal int ResolveCameraIndex(Guid cameraId)
    {
        if (cameraId == OriginalCameraSettings.SelectionId) return 0;
        var index = Cameras.FindIndex(camera => camera.SelectionId == cameraId);
        return index < 0 ? -1 : index + 1;
    }

    internal string GetCameraPath(Guid cameraId)
    {
        var index = ResolveCameraIndex(cameraId);
        return index switch
        {
            0 => OriginalVideoTiming?.Item.FilePath ?? OriginalCameraSettings.FilePath,
            > 0 when index - 1 < Cameras.Count => Cameras[index - 1].FilePath,
            _ => string.Empty
        };
    }

    internal CameraSourceEntry? GetCameraSettings(int cameraIndex) => cameraIndex switch
    {
        0 => OriginalCameraSettings,
        > 0 when cameraIndex - 1 < Cameras.Count => Cameras[cameraIndex - 1],
        _ => null
    };

    private void UpdateSelectedCamera(Action<CameraSourceEntry> update)
    {
        var cameras = Cameras;
        var updateOriginal = false;
        foreach (var index in selectedCameraIndices)
        {
            if (index < 0)
            {
                update(OriginalCameraSettings);
                updateOriginal = true;
                continue;
            }
            if (index >= cameras.Count) continue;
            var camera = cameras[index];
            update(camera);
            cameras = cameras.SetItem(index, camera);
        }
        if (!ReferenceEquals(cameras, Cameras)) Cameras = cameras;
        if (updateOriginal) OnPropertyChanged(nameof(OriginalCameraSettings));
    }

    private static ImmutableList<CameraSourceEntry> EnsureCameraVolumesAreIndependent(ImmutableList<CameraSourceEntry> entries)
    {
        var seen = new HashSet<Animation>(ReferenceEqualityComparer.Instance);
        var result = entries;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (seen.Add(entry.CameraVolume)) continue;

            // Animation is mutable. If a deserialized/copied camera list contains
            // a shared Volume instance, editing one camera would silently change
            // every camera that references it. Give each entry its own animation.
            result = result.SetItem(index, new CameraSourceEntry
            {
                FilePath = entry.FilePath,
                SelectionId = entry.SelectionId,
                SyncOffset = entry.SyncOffset,
                X = entry.X,
                Y = entry.Y,
                Rotation = entry.Rotation,
                Scale = entry.Scale,
                Opacity = entry.Opacity,
                CameraVolume = CameraSourceEntry.CopyAnimation(entry.CameraVolume),
                AudioTrackIndex = entry.AudioTrackIndex,
                Effects = entry.Effects,
                AudioEffects = entry.AudioEffects
            });
        }
        return result;
    }

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) =>
        new MultiCamEffectProcessor(devices, this);

    public override IEnumerable<string> GetFiles() => Cameras
        .SelectMany(camera => new[] { camera.FilePath }
            .Concat(camera.Effects.OfType<IFileItem>().SelectMany(item => item.GetFiles()))
            .Concat(camera.AudioEffects.OfType<IFileItem>().SelectMany(item => item.GetFiles())))
        .Concat(OriginalCameraSettings.Effects.OfType<IFileItem>().SelectMany(item => item.GetFiles()))
        .Concat(OriginalCameraSettings.AudioEffects.OfType<IFileItem>().SelectMany(item => item.GetFiles()))
        .Concat(MultiScreenPlacements.SelectMany(placement => placement.Effects.OfType<IFileItem>().SelectMany(item => item.GetFiles())))
        .Concat(MultiScreenPlacements.SelectMany(placement => placement.AudioEffects.OfType<IFileItem>().SelectMany(item => item.GetFiles())))
        .Where(File.Exists);

    public override void ReplaceFile(string from, string to)
    {
        foreach (var camera in Cameras)
            foreach (var nested in camera.Effects.OfType<IFileItem>())
                nested.ReplaceFile(from, to);
        foreach (var nested in OriginalCameraSettings.Effects.OfType<IFileItem>())
            nested.ReplaceFile(from, to);
        foreach (var nested in OriginalCameraSettings.AudioEffects.OfType<IFileItem>())
            nested.ReplaceFile(from, to);
        foreach (var placement in MultiScreenPlacements)
        {
            foreach (var nested in placement.Effects.OfType<IFileItem>())
                nested.ReplaceFile(from, to);
            foreach (var nested in placement.AudioEffects.OfType<IFileItem>())
                nested.ReplaceFile(from, to);
        }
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
                CameraVolume = camera.CameraVolume,
                AudioTrackIndex = camera.AudioTrackIndex,
                Effects = camera.Effects,
                AudioEffects = camera.AudioEffects
            }
            : camera).ToImmutableList();
    }

    protected override IEnumerable<IAnimatable> GetAnimatables() => [ActiveCamera, TransitionDuration, TransitionParameter, GroupSplitSettings, OriginalCameraSettings, .. Cameras.Cast<IAnimatable>(), .. MultiScreenPlacements.Cast<IAnimatable>()];

    internal int GetScreenSplitCameraCount(int frame, int length, int fps)
    {
        var settings = GroupSplitSettings;
        var count = settings.LayoutMode == SplitLayoutMode.Grid
            ? settings.GridRows.Take(settings.GridRowCount).Sum(row => row.Columns)
            : (int)Math.Round(settings.SplitCount.GetValue(frame, length, fps));
        return Math.Clamp(count, 1, 1000);
    }
}




