using System.Runtime.CompilerServices;
using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace MultiCamPlugin;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class SelectedCameraVideoEffectSelectorAttribute : VideoEffectSelectorAttribute
{
    private sealed record Subscription(MultiCamEffect[] Effects, EventHandler Handler);
    private readonly ConditionalWeakTable<FrameworkElement, Subscription> subscriptions = new();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        RemoveSubscription(control);
        base.SetBindings(control, itemProperties);
        var effects = itemProperties.Select(property => property.PropertyOwner).OfType<MultiCamEffect>().Distinct().ToArray();
        if (effects.Length == 0) return;
        EventHandler handler = (_, _) => base.SetBindings(control, itemProperties);
        foreach (var effect in effects) effect.SelectedCameraChanged += handler;
        subscriptions.Add(control, new Subscription(effects, handler));
    }

    public override void ClearBindings(FrameworkElement control)
    {
        RemoveSubscription(control);
        base.ClearBindings(control);
    }

    private void RemoveSubscription(FrameworkElement control)
    {
        if (!subscriptions.TryGetValue(control, out var subscription)) return;
        foreach (var effect in subscription.Effects) effect.SelectedCameraChanged -= subscription.Handler;
        subscriptions.Remove(control);
    }
}

[AttributeUsage(AttributeTargets.Property)]
internal sealed class SelectedCameraAudioEffectSelectorAttribute : AudioEffectSelectorAttribute
{
    private sealed record Subscription(MultiCamEffect[] Effects, EventHandler Handler);
    private readonly ConditionalWeakTable<FrameworkElement, Subscription> subscriptions = new();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        RemoveSubscription(control);
        base.SetBindings(control, itemProperties);
        var effects = itemProperties.Select(property => property.PropertyOwner).OfType<MultiCamEffect>().Distinct().ToArray();
        if (effects.Length == 0) return;
        EventHandler handler = (_, _) => base.SetBindings(control, itemProperties);
        foreach (var effect in effects) effect.SelectedCameraChanged += handler;
        subscriptions.Add(control, new Subscription(effects, handler));
    }

    public override void ClearBindings(FrameworkElement control)
    {
        RemoveSubscription(control);
        base.ClearBindings(control);
    }

    private void RemoveSubscription(FrameworkElement control)
    {
        if (!subscriptions.TryGetValue(control, out var subscription)) return;
        foreach (var effect in subscription.Effects) effect.SelectedCameraChanged -= subscription.Handler;
        subscriptions.Remove(control);
    }
}

[AttributeUsage(AttributeTargets.Property)]
internal sealed class SelectedPlacementVideoEffectSelectorAttribute : VideoEffectSelectorAttribute
{
    private sealed record Subscription(MultiCamEffect[] Effects, EventHandler Handler);
    private readonly ConditionalWeakTable<FrameworkElement, Subscription> subscriptions = new();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        RemoveSubscription(control);
        base.SetBindings(control, itemProperties);
        var effects = itemProperties.Select(property => property.PropertyOwner).OfType<MultiCamEffect>().Distinct().ToArray();
        if (effects.Length == 0) return;
        EventHandler handler = (_, _) => base.SetBindings(control, itemProperties);
        foreach (var effect in effects) effect.SelectedPlacementChanged += handler;
        subscriptions.Add(control, new Subscription(effects, handler));
    }

    public override void ClearBindings(FrameworkElement control)
    {
        RemoveSubscription(control);
        base.ClearBindings(control);
    }

    private void RemoveSubscription(FrameworkElement control)
    {
        if (!subscriptions.TryGetValue(control, out var subscription)) return;
        foreach (var effect in subscription.Effects) effect.SelectedPlacementChanged -= subscription.Handler;
        subscriptions.Remove(control);
    }
}

[AttributeUsage(AttributeTargets.Property)]
internal sealed class SelectedPlacementAudioEffectSelectorAttribute : AudioEffectSelectorAttribute
{
    private sealed record Subscription(MultiCamEffect[] Effects, EventHandler Handler);
    private readonly ConditionalWeakTable<FrameworkElement, Subscription> subscriptions = new();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        RemoveSubscription(control);
        base.SetBindings(control, itemProperties);
        var effects = itemProperties.Select(property => property.PropertyOwner).OfType<MultiCamEffect>().Distinct().ToArray();
        if (effects.Length == 0) return;
        EventHandler handler = (_, _) => base.SetBindings(control, itemProperties);
        foreach (var effect in effects) effect.SelectedPlacementChanged += handler;
        subscriptions.Add(control, new Subscription(effects, handler));
    }

    public override void ClearBindings(FrameworkElement control)
    {
        RemoveSubscription(control);
        base.ClearBindings(control);
    }

    private void RemoveSubscription(FrameworkElement control)
    {
        if (!subscriptions.TryGetValue(control, out var subscription)) return;
        foreach (var effect in subscription.Effects) effect.SelectedPlacementChanged -= subscription.Handler;
        subscriptions.Remove(control);
    }
}
