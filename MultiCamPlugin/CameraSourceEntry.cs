using System.Collections.Immutable;
using Newtonsoft.Json;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Plugin.Effects;

namespace MultiCamPlugin;

public sealed class CameraSourceEntry : Animatable
{
    public Guid SelectionId { get; set; } = Guid.NewGuid();
    [JsonIgnore]
    [System.ComponentModel.DataAnnotations.Display(AutoGenerateField = false)]
    public bool IsOriginal { get; internal set; }
    private string filePath = string.Empty;
    private TimeSpan syncOffset;
    private Animation x = new(0, -100000, 100000);
    private Animation y = new(0, -100000, 100000);
    private Animation rotation = new(0, -100000, 100000);
    private Animation scale = new(100, 0, 100000);
    private Animation opacity = new(100, 0, 100);
    private Animation cameraVolume = new(100, 0, 10000);
    private int audioTrackIndex;
    private int cameraNumber = 2;
    private bool isVisible = true;
    private ImmutableList<IVideoEffect> effects = [];
    private ImmutableList<IAudioEffect> audioEffects = [];

    public string FilePath { get => filePath; set => Set(ref filePath, value, nameof(FilePath), nameof(DisplayName)); }
    public string DisplayName => System.IO.Path.GetFileName(FilePath);
    public bool IsVisible { get => isVisible; set => Set(ref isVisible, value); }
    [JsonIgnore]
    [System.ComponentModel.DataAnnotations.Display(AutoGenerateField = false)]
    public int CameraNumber { get => cameraNumber; private set => Set(ref cameraNumber, value); }
    internal void SetCameraNumber(int value) => CameraNumber = value;

    [System.ComponentModel.DataAnnotations.Display(Name = "再生開始位置")]
    [YukkuriMovieMaker.Commons.TimeSpanRange("-41.15:59:59.99", "41.15:59:59.99")]
    [YukkuriMovieMaker.Commons.TimeSpanDefaultValue]
    [YukkuriMovieMaker.Controls.TimeSpanEditor(DefaultMin = "-00:00:10.00", DefaultMax = "00:00:10.00")]
    public TimeSpan SyncOffset { get => syncOffset; set => Set(ref syncOffset, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "X")]
    [AnimationSlider("F0", "px", -500, 500)]
    public Animation X { get => x; set => Set(ref x, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "Y")]
    [AnimationSlider("F0", "px", -500, 500)]
    public Animation Y { get => y; set => Set(ref y, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "回転角")]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation Rotation { get => rotation; set => Set(ref rotation, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "拡大率")]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Scale { get => scale; set => Set(ref scale, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "不透明度")]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Opacity { get => opacity; set => Set(ref opacity, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "音量")]
    [AnimationSlider("F1", "%", 0, 100)]
    [JsonProperty("Volume")]
    public Animation CameraVolume { get => cameraVolume; set => Set(ref cameraVolume, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "音声トラック")]
    [YukkuriMovieMaker.Controls.TextBoxSlider("F0", "", 0, 3)]
    [System.ComponentModel.DataAnnotations.Range(0, 100000)]
    [System.ComponentModel.DefaultValue(0)]
    public int AudioTrackIndex { get => audioTrackIndex; set => Set(ref audioTrackIndex, value); }

    public ImmutableList<IVideoEffect> Effects { get => effects; set => Set(ref effects, value); }

    [System.ComponentModel.DataAnnotations.Display(Name = "音声エフェクト")]
    [AudioEffectSelector]
    public ImmutableList<IAudioEffect> AudioEffects { get => audioEffects; set => Set(ref audioEffects, value); }

    internal static Animation CopyAnimation(Animation source)
    {
        var copy = new Animation(source.DefaultValue, source.MinValue, source.MaxValue, source.Loop);
        copy.CopyFrom(source);
        return copy;
    }

    internal static ImmutableList<T> CopyEffects<T>(ImmutableList<T> source) where T : class
    {
        var settings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.Auto };
        return source.Select(effect =>
        {
            try
            {
                var json = JsonConvert.SerializeObject(effect, settings);
                return JsonConvert.DeserializeObject(json, effect.GetType(), settings) as T ?? effect;
            }
            catch { return effect; }
        }).ToImmutableList();
    }

    protected override IEnumerable<IAnimatable> GetAnimatables() =>
        [X, Y, Rotation, Scale, Opacity, CameraVolume, .. effects.OfType<IAnimatable>(), .. audioEffects.OfType<IAnimatable>()];
}
