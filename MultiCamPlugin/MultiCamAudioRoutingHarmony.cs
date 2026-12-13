using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Project.Items;

namespace MultiCamPlugin;

/// <summary>
/// Inserts the camera audio router into YMM4's runtime audio chain without adding a
/// second, user-visible audio effect to the project item.
/// </summary>
internal static class MultiCamAudioRoutingHarmony
{
    private sealed record AudioChainScope(VideoItem? Item, MultiCamEffect? Effect, int Fps, AudioChainScope? Parent);
    private sealed record VolumePanScope(MultiCamEffect Effect, VideoItem Item, int Fps);

    private const string HarmonyId = "com.haisangames813.multicam.audio-routing";
    private static readonly AsyncLocal<AudioChainScope?> currentAudioScope = new();
    private static readonly ConditionalWeakTable<object, VolumePanScope> volumePanScopes = new();
    private static PropertyInfo? positionProperty;
    private static PropertyInfo? hzProperty;
    private static AssemblyLoadContext? harmonyLoadContext;
    private static object? harmonyInstance;
    private static bool installed;

    public static void Install()
    {
        if (installed) return;

        try
        {
            var harmonyPath = Path.Combine(Path.GetDirectoryName(typeof(MultiCamAudioRoutingHarmony).Assembly.Location)!, "0Harmony.dll");
            if (!File.Exists(harmonyPath))
                throw new FileNotFoundException("プラグインフォルダーに0Harmony.dllがありません。", harmonyPath);

            // Load Harmony in a private context. Other YMM4 plugins bundle 2.4.x,
            // which cannot patch CoreCLR 11 and must not shadow our 3.0.0-rc.8 copy.
            harmonyLoadContext = new AssemblyLoadContext(HarmonyId, isCollectible: false);
            var harmonyAssembly = harmonyLoadContext.LoadFromAssemblyPath(harmonyPath);
            var harmonyType = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true)!;
            var harmonyMethodType = harmonyAssembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
            harmonyInstance = Activator.CreateInstance(harmonyType, HarmonyId)
                ?? throw new InvalidOperationException("Harmonyインスタンスを作成できません。");
            var patchMethod = harmonyType.GetMethod("Patch", BindingFlags.Instance | BindingFlags.Public, [
                typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType
            ]) ?? throw new MissingMethodException(harmonyType.FullName, "Patch");

            var effectedItemSource = typeof(VideoItem).Assembly.GetType("YukkuriMovieMaker.Player.Audio.EffectedItemSource")
                ?? throw new TypeLoadException("YukkuriMovieMaker.Player.Audio.EffectedItemSource が見つかりません。");
            var constructor = effectedItemSource
                .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(ctor =>
                {
                    var parameters = ctor.GetParameters();
                    return parameters.Length >= 2 &&
                        parameters[0].ParameterType == typeof(IAudioItem) &&
                        parameters[1].ParameterType.FullName == "YukkuriMovieMaker.Project.Scene";
                }) ?? throw new MissingMethodException(effectedItemSource.FullName, ".ctor(IAudioItem, Scene, ...)");

            InvokePatch(patchMethod, harmonyMethodType, constructor,
                prefix: nameof(AudioChainConstructorPrefix),
                postfix: nameof(AudioChainConstructorPostfix),
                finalizer: nameof(AudioChainConstructorFinalizer));

            var audioEffectsGetter = typeof(VideoItem).GetProperty(nameof(VideoItem.AudioEffects))?.GetMethod
                ?? throw new MissingMethodException(typeof(VideoItem).FullName, "get_AudioEffects");
            InvokePatch(patchMethod, harmonyMethodType, audioEffectsGetter,
                postfix: nameof(AudioEffectsGetterPostfix));

            var volumePanType = typeof(VideoItem).Assembly.GetType("YukkuriMovieMaker.Player.Audio.Effects.VolumePanEffect")
                ?? throw new TypeLoadException("YukkuriMovieMaker.Player.Audio.Effects.VolumePanEffect が見つかりません。");
            var volumePanConstructor = volumePanType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(ctor =>
                {
                    var parameters = ctor.GetParameters();
                    return parameters.Length == 5 && parameters[0].ParameterType == typeof(TimeSpan);
                }) ?? throw new MissingMethodException(volumePanType.FullName, ".ctor(TimeSpan, Animation, Animation, double, double)");
            InvokePatch(patchMethod, harmonyMethodType, volumePanConstructor,
                postfix: nameof(VolumePanConstructorPostfix));

            var durationGetter = volumePanType.GetProperty("Duration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod
                ?? throw new MissingMethodException(volumePanType.FullName, "get_Duration");
            InvokePatch(patchMethod, harmonyMethodType, durationGetter,
                postfix: nameof(VolumePanDurationPostfix));

            var readMethod = volumePanType.GetMethod("read", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                [typeof(float[]), typeof(int), typeof(int)])
                ?? throw new MissingMethodException(volumePanType.FullName, "read(float[], int, int)");
            InvokePatch(patchMethod, harmonyMethodType, readMethod,
                prefix: nameof(VolumePanReadPrefix));

            installed = true;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[MultiCamPlugin] Harmony 音声ルーティングの初期化に失敗しました: {ex}");
        }
    }

    private static void InvokePatch(MethodInfo patchMethod, Type harmonyMethodType, MethodBase original,
        string? prefix = null, string? postfix = null, string? finalizer = null)
    {
        object? CreatePatchMethod(string? name) => name is null
            ? null
            : Activator.CreateInstance(harmonyMethodType, typeof(MultiCamAudioRoutingHarmony).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeof(MultiCamAudioRoutingHarmony).FullName, name));

        patchMethod.Invoke(harmonyInstance, [
            original,
            CreatePatchMethod(prefix),
            CreatePatchMethod(postfix),
            null,
            CreatePatchMethod(finalizer)
        ]);
    }

    private static void AudioChainConstructorPrefix(object[] __args, out AudioChainScope? __state)
    {
        __state = currentAudioScope.Value;
        var item = __args.OfType<VideoItem>().FirstOrDefault();
        var effect = item?.VideoEffects.OfType<MultiCamEffect>().FirstOrDefault(candidate => candidate.IsEnabled);
        var fps = __args.Length > 3 && __args[3] is int itemFps ? Math.Max(1, itemFps) : 30;
        currentAudioScope.Value = new AudioChainScope(item, effect, fps, __state);
    }

    private static void AudioChainConstructorPostfix(AudioChainScope? __state) => currentAudioScope.Value = __state;

    private static Exception? AudioChainConstructorFinalizer(Exception? __exception, AudioChainScope? __state)
    {
        currentAudioScope.Value = __state;
        return __exception;
    }

    private static void AudioEffectsGetterPostfix(VideoItem __instance, ref ImmutableList<IAudioEffect> __result)
    {
        var scope = currentAudioScope.Value;
        if (!ReferenceEquals(scope?.Item, __instance)) return;

        var videoEffect = scope.Effect;
        if (videoEffect is null) return;

        videoEffect.SetAudioRoutingTiming(__instance);
        var router = new MultiCamAudioEffect();
        router.ConfigureForRuntime(__instance, videoEffect);
        __result = __result.Where(effect => effect is not MultiCamAudioEffect).ToImmutableList().Add(router);
    }

    private static void VolumePanConstructorPostfix(object __instance)
    {
        var scope = currentAudioScope.Value;
        if (scope?.Item is null || scope.Effect is null) return;
        volumePanScopes.Remove(__instance);
        volumePanScopes.Add(__instance, new VolumePanScope(scope.Effect, scope.Item, scope.Fps));
        positionProperty ??= __instance.GetType().GetProperty("Position", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        hzProperty ??= __instance.GetType().GetProperty("Hz", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }

    private static void VolumePanDurationPostfix(object __instance, ref long __result)
    {
        if (!volumePanScopes.TryGetValue(__instance, out var scope) || scope.Effect.Cameras.Count == 0) return;
        if (__instance is IAudioEffectProcessor processor && processor.Input is { } input)
            __result = input.Duration;
    }

    private static bool VolumePanReadPrefix(object __instance, float[] destBuffer, int offset, int count, ref int __result)
    {
        if (!volumePanScopes.TryGetValue(__instance, out var scope) ||
            __instance is not IAudioEffectProcessor processor || processor.Input is not { } input)
            return true;

        // In split mode the router mixes the original and every visible camera.
        // Let YMM4 apply the parent item's standard volume/pan to that final mix.
        if (scope.Effect.DisplayMode is MultiCamDisplayMode.ScreenSplit or MultiCamDisplayMode.MultiScreen) return true;

        var position = Convert.ToInt64(positionProperty?.GetValue(__instance) ?? 0L);
        var hz = Math.Max(1, Convert.ToInt32(hzProperty?.GetValue(__instance) ?? 48000));
        var frame = (int)Math.Floor(position / (2d * hz) * scope.Fps);
        var durationFrames = Math.Max(1, scope.Item.Length);
        var camera = (int)Math.Round(scope.Effect.ActiveCamera.GetValue(frame, durationFrames, scope.Fps), MidpointRounding.AwayFromZero);
        if (camera <= 1) return true;

        // VideoItem.VolumePanEffect is downstream of the injected camera router.
        // Bypass its original-item volume/mute gate for external cameras; their
        // per-camera volume has already been applied by MultiCamAudioEffectProcessor.
        __result = input.Read(destBuffer, offset, count);
        return false;
    }
}
