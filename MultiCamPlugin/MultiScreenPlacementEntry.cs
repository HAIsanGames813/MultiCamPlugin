using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Plugin.Effects;

namespace MultiCamPlugin;

public sealed class MultiScreenPlacementEntry : Animatable
{
    private Guid cameraId;
    private Animation x = new(0, -100000, 100000);
    private Animation y = new(0, -100000, 100000);
    private Animation rotation = new(0, -100000, 100000);
    private Animation scale = new(100, 0, 100000);
    private Animation opacity = new(100, 0, 100);
    private bool isVisible = true;
    private string note = string.Empty;
    private ImmutableList<IVideoEffect> effects = [];
    private ImmutableList<IAudioEffect> audioEffects = [];

    [JsonIgnore]
    [Display(AutoGenerateField = false)]
    public Guid Id { get; } = Guid.NewGuid();

    [Display(AutoGenerateField = false)]
    public Guid CameraId { get => cameraId; set => Set(ref cameraId, value); }

    public bool IsVisible { get => isVisible; set => Set(ref isVisible, value); }

    public string Note { get => note; set => Set(ref note, value ?? string.Empty); }

    [Display(Name = "X")]
    [AnimationSlider("F0", "px", -500, 500)]
    public Animation X { get => x; set => Set(ref x, value); }

    [Display(Name = "Y")]
    [AnimationSlider("F0", "px", -500, 500)]
    public Animation Y { get => y; set => Set(ref y, value); }

    [Display(Name = "回転角")]
    [AnimationSlider("F1", "°", -360, 360)]
    public Animation Rotation { get => rotation; set => Set(ref rotation, value); }

    [Display(Name = "拡大率")]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Scale { get => scale; set => Set(ref scale, value); }

    [Display(Name = "不透明度")]
    [AnimationSlider("F1", "%", 0, 100)]
    public Animation Opacity { get => opacity; set => Set(ref opacity, value); }

    [Display(Name = "映像エフェクト")]
    [VideoEffectSelector]
    public ImmutableList<IVideoEffect> Effects { get => effects; set => Set(ref effects, value); }

    [Display(Name = "音声エフェクト")]
    [AudioEffectSelector]
    public ImmutableList<IAudioEffect> AudioEffects { get => audioEffects; set => Set(ref audioEffects, value); }

    internal MultiScreenPlacementEntry Duplicate()
    {
        return new MultiScreenPlacementEntry
        {
            CameraId = CameraId,
            X = CameraSourceEntry.CopyAnimation(X),
            Y = CameraSourceEntry.CopyAnimation(Y),
            Rotation = CameraSourceEntry.CopyAnimation(Rotation),
            Scale = CameraSourceEntry.CopyAnimation(Scale),
            Opacity = CameraSourceEntry.CopyAnimation(Opacity),
            IsVisible = IsVisible,
            Note = Note,
            Effects = CloneEffects(Effects),
            AudioEffects = CloneEffects(AudioEffects)
        };
    }

    private static ImmutableList<T> CloneEffects<T>(ImmutableList<T> effects) where T : class
    {
        var settings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.Auto };
        return effects.Select(effect =>
        {
            try
            {
                var json = JsonConvert.SerializeObject(effect, settings);
                return JsonConvert.DeserializeObject(json, effect.GetType(), settings) as T ?? effect;
            }
            catch
            {
                return effect;
            }
        }).ToImmutableList();
    }

    protected override IEnumerable<IAnimatable> GetAnimatables() =>
        [X, Y, Rotation, Scale, Opacity, .. Effects.OfType<IAnimatable>(), .. AudioEffects.OfType<IAnimatable>()];
}
