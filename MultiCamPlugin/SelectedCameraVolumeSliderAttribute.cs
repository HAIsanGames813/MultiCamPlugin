using System.Runtime.CompilerServices;
using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace MultiCamPlugin;

/// <summary>
/// Rebinds the standard YMM4 animation slider when the camera list selection
/// changes. AnimationSliderAttribute otherwise keeps the first Animation object
/// it received, which made the camera volume row continue editing camera 2.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
internal class SelectedCameraAnimationSliderAttribute : AnimationSliderAttribute
{
    private sealed record Subscription(MultiCamEffect[] Effects, EventHandler Handler, ItemProperty[] Properties);

    private readonly ConditionalWeakTable<FrameworkElement, Subscription> subscriptions = new();

    public SelectedCameraAnimationSliderAttribute(string format, string unit, double min, double max) : base(format, unit, min, max) { }

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        RemoveSubscription(control);
        base.SetBindings(control, itemProperties);

        var effects = itemProperties
            .Select(property => property.PropertyOwner)
            .OfType<MultiCamEffect>()
            .Distinct()
            .ToArray();
        if (effects.Length == 0) return;

        EventHandler handler = (_, _) => base.SetBindings(control, itemProperties);
        foreach (var effect in effects)
            effect.SelectedCameraChanged += handler;
        subscriptions.Add(control, new Subscription(effects, handler, itemProperties));
    }

    public override void ClearBindings(FrameworkElement control)
    {
        RemoveSubscription(control);
        base.ClearBindings(control);
    }

    private void RemoveSubscription(FrameworkElement control)
    {
        if (!subscriptions.TryGetValue(control, out var subscription)) return;
        foreach (var effect in subscription.Effects)
            effect.SelectedCameraChanged -= subscription.Handler;
        subscriptions.Remove(control);
    }
}

[AttributeUsage(AttributeTargets.Property)]
internal sealed class SelectedCameraVolumeSliderAttribute() : SelectedCameraAnimationSliderAttribute("F1", "%", 0, 100);
