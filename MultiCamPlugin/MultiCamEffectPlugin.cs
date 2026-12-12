#if NET11_0
using YukkuriMovieMaker.Plugin.Update;
#endif
using YukkuriMovieMaker.Plugin;

namespace MultiCamPlugin;

/// <summary>プラグインポータルに表示するプラグイン情報。</summary>
public sealed class MultiCamEffectPlugin : IPlugin
{
    static MultiCamEffectPlugin() => MultiCamAudioRoutingHarmony.Install();

    public string Name => "マルチカム";

#if NET11_0_OR_GREATER
#pragma warning disable CS0618 // IPlugin.Updater は YMM4 が提供するBeta API
    public IPluginUpdater? Updater { get; } =
        new GitHubReleasesPluginUpdater<MultiCamEffectPlugin>("HAIsanGames813", "MultiCamPlugin");
#pragma warning restore CS0618
#endif
}
