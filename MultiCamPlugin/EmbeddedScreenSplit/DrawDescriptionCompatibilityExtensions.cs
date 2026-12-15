using System.Reflection;
using YukkuriMovieMaker.Player.Video;

namespace MultiCamPlugin.EmbeddedScreenSplit;

/// <summary>
/// YMM4 added DrawDescription.SetCustomValue after some supported versions.
/// Call it dynamically when present, while retaining compatibility with older APIs.
/// </summary>
internal static class DrawDescriptionCompatibilityExtensions
{
    private static readonly MethodInfo? setCustomValue = typeof(DrawDescription)
        .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .FirstOrDefault(method => method.Name == "SetCustomValue" && method.GetParameters().Length == 2);

    public static DrawDescription SetCustomValue<T>(this DrawDescription description, T value, string key)
    {
        if (setCustomValue is null) return description;

        var method = setCustomValue.IsGenericMethodDefinition
            ? setCustomValue.MakeGenericMethod(typeof(T))
            : setCustomValue;
        return method.Invoke(description, [value, key]) is DrawDescription result ? result : description;
    }
}
