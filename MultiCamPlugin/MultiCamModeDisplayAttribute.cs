using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.ItemEditor;

namespace MultiCamPlugin;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class MultiCamModeDisplayAttribute(
    string mode,
    string groupName,
    string name,
    int order,
    string? description = null) : CustomDisplayAttributeBase
{
    public override string? GetGroupName(object instance) => groupName;
    public override string? GetName(object instance) => name;
    public override string? GetDescription(object instance) => description;
    public override int? GetOrder(object instance) => order;
    public override bool? GetAutoGenerateField(object instance) => null;
    public override bool? GetAutoGenerateFilter(object instance) =>
        instance is MultiCamEffect effect && mode switch
        {
            "all" => true,
            "camera" => effect.HasSelectedCamera,
            "placement" => effect.DisplayMode == MultiCamDisplayMode.MultiScreen && effect.HasSelectedPlacement,
            "split" => effect.DisplayMode == MultiCamDisplayMode.ScreenSplit,
            "single" => effect.DisplayMode == MultiCamDisplayMode.SingleScreen,
            "multi" => effect.DisplayMode == MultiCamDisplayMode.MultiScreen,
            _ => false
        };
}
