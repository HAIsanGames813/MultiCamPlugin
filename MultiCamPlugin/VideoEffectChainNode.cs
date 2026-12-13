using System.Collections.Immutable;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

namespace MultiCamPlugin;

/// <summary>
/// Keeps each camera's nested effect processors on an isolated Direct2D input/output chain.
/// This follows the chain lifetime and input ownership pattern used by AddShapeEffect.
/// </summary>
internal sealed class VideoEffectChainNode : IDisposable
{
    private readonly IGraphicsDevicesAndContext devices;
    private readonly AffineTransform2D inputTransform;
    private readonly AffineTransform2D outputTransform;
    private readonly ID2D1Bitmap empty;
    private readonly List<(IVideoEffect Effect, IVideoEffectProcessor Processor)> chain = [];
    private readonly ID2D1Image output;
    private int frame;
    private int length = 1;
    private bool disposed;
    private ImmutableList<IVideoEffect>? configuredEffects;

    public ID2D1Image Output => output;

    public VideoEffectChainNode(IGraphicsDevicesAndContext devices)
    {
        this.devices = devices;
        empty = devices.DeviceContext.CreateEmptyBitmap();
        inputTransform = new AffineTransform2D(devices.DeviceContext);
        inputTransform.SetInput(0, empty, true);
        outputTransform = new AffineTransform2D(devices.DeviceContext);
        using var input = inputTransform.Output;
        outputTransform.SetInput(0, input, true);
        output = outputTransform.Output;
    }

    public void UpdateChain(ImmutableList<IVideoEffect> effects)
    {
        if (ReferenceEquals(configuredEffects, effects)) return;
        configuredEffects = effects;
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (effects.Contains(chain[i].Effect)) continue;
            chain[i].Processor.ClearInput();
            chain[i].Processor.Dispose();
            chain.RemoveAt(i);
        }

        var old = chain.ToList();
        var remaining = old.Select(pair => pair.Effect).ToList();
        chain.Clear();
        foreach (var effect in effects)
        {
            var index = remaining.IndexOf(effect);
            if (index < 0)
                chain.Add((effect, effect.CreateVideoEffect(devices)));
            else
            {
                chain.Add((effect, old[index].Processor));
                remaining.RemoveAt(index);
            }
        }
    }

    public void SetInput(ID2D1Image? input) => inputTransform.SetInput(0, input ?? empty, true);

    public DrawDescription UpdateOutput(EffectDescription description, DrawDescription drawDescription)
    {
        frame = description.ItemPosition.Frame;
        length = Math.Max(1, description.ItemDuration.Frame);
        var draw = drawDescription;
        using var transformedInput = inputTransform.Output;
        ID2D1Image image = transformedInput;
        for (var i = 0; i < chain.Count; i++)
        {
            var (effect, processor) = chain[i];
            if (!effect.IsEnabled) continue;
            processor.SetInput(image);
            var itemDescription = new TimelineItemSourceDescription(description, frame, length, description.Layer);
                var effectDescription = new EffectDescription(
                    itemDescription,
                    draw,
                    description.InputIndex,
                    description.InputCount,
                    description.GroupIndex,
                    description.GroupCount);
            draw = processor.Update(effectDescription);
            image = processor.Output;
        }
        outputTransform.SetInput(0, image, true);
        return draw;
    }

    public void ClearInput()
    {
        configuredEffects = null;
        inputTransform.SetInput(0, empty, true);
        using (var transformedInput = inputTransform.Output)
            outputTransform.SetInput(0, transformedInput, true);
        foreach (var (_, processor) in chain)
        {
            processor.ClearInput();
            processor.Dispose();
        }
        chain.Clear();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var (_, processor) in chain)
        {
            processor.ClearInput();
            processor.Dispose();
        }
        chain.Clear();
        outputTransform.SetInput(0, null, true);
        outputTransform.Dispose();
        inputTransform.SetInput(0, null, true);
        inputTransform.Dispose();
        empty.Dispose();
        output.Dispose();
    }
}
