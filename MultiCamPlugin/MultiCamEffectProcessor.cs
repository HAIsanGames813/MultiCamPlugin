using System.Collections.Immutable;
using System.IO;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Plugin.Transition;

namespace MultiCamPlugin;

internal sealed class MultiCamEffectProcessor : IVideoEffectProcessor
{
    private sealed record CameraCut(int Frame, int BeforeCamera, int AfterCamera, int StartFrame, int Length, int LocalFrame);

    private readonly MultiCamEffect effect;
    private readonly IGraphicsDevicesAndContext devices;
    private readonly List<(CameraSourceEntry Entry, IVideoFileSource? Source, string FilePath, ImmutableList<IVideoEffect> Effects)> cameras = [];
    private readonly List<VideoEffectChainNode?> cameraChains = [];
    private Vortice.Direct2D1.ID2D1Image? input;
    private Vortice.Direct2D1.ID2D1Image? processedOutput;
    private ITransitionSource? transitionSource;
    private int transitionFrame = -1;
    private Type? transitionType;
    private ITransitionParameter? transitionParameter;
    private Vortice.Direct2D1.ID2D1Image? transitionBefore;
    private Vortice.Direct2D1.ID2D1Image? transitionAfter;
    private int selectedIndex = -1;

    public Vortice.Direct2D1.ID2D1Image Output =>
        processedOutput ?? (selectedIndex == 0
            ? input ?? throw new InvalidOperationException("エフェクト入力がありません。")
            : selectedIndex > 0 && selectedIndex <= cameras.Count && cameras[selectedIndex - 1].Source is { } active
                ? active.Output
                : input ?? throw new InvalidOperationException("エフェクト入力がありません。"));

    public MultiCamEffectProcessor(IGraphicsDevicesAndContext devices, MultiCamEffect effect)
    {
        this.effect = effect;
        this.devices = devices;
        RebuildSources();
    }

    public DrawDescription Update(EffectDescription description)
    {
        processedOutput = null;
        var frame = description.ItemPosition.Frame;
        var length = description.ItemDuration.Frame;
        var fps = Math.Max(1, description.FPS);
        EnsureSourcesMatchEffect();
        if (cameras.Count == 0)
        {
            selectedIndex = -1;
            processedOutput = input;
            return description.DrawDescription;
        }

        // Match YMM4 VideoItem's own ContentOffset and animated PlaybackRateMap calculation.
        var originalSourceTime = effect.OriginalVideoTiming?.GetSourceTime(description.ItemPosition, description.ItemDuration, fps)
            ?? description.ItemPosition.Time;
        selectedIndex = (int)Math.Round(effect.ActiveCamera.GetValue(frame, length, fps), MidpointRounding.AwayFromZero) - 1;
        // Camera 1 is the original item; each registered camera adds one index.
        // Therefore the last valid selector index is equal to Cameras.Count.
        if (selectedIndex < 0 || selectedIndex > cameras.Count) selectedIndex = 0;

        var transitionFrames = Math.Clamp((int)Math.Round(effect.TransitionDuration.GetValue(frame, length, fps) * fps), 0, fps * 10);
        var cut = FindTransition(frame, length, fps, transitionFrames);
        if (cut is null) ReleaseTransitionSource();
        var activeCameras = new HashSet<int> { selectedIndex };
        if (cut is not null)
        {
            activeCameras.Add(cut.BeforeCamera);
            activeCameras.Add(cut.AfterCamera);
        }

        // Stop decoding cameras outside the active cut. Only the selected camera and
        // the two inputs used by a transition are kept alive.
        for (var i = 0; i < cameras.Count; i++)
        {
            if (activeCameras.Contains(i + 1))
            {
                var (entry, source, path, effects) = cameras[i];
                if (source is null && File.Exists(path))
                {
                    try { source = VideoFileSourceFactory.Create(devices, path); }
                    catch { source = null; }
                    cameras[i] = (entry, source, path, effects);
                }
                if (source is not null)
                {
                    var sourceTime = originalSourceTime + entry.SyncOffset;
                    source.Update(TimeSpan.FromSeconds(Math.Clamp(sourceTime.TotalSeconds, 0, Math.Max(0, source.Duration.TotalSeconds))));
                }
            }
            else if (cameras[i].Source is { } idleSource)
            {
                ReleaseCameraChain(i);
                idleSource.Dispose();
                var (entry, _, path, effects) = cameras[i];
                cameras[i] = (entry, null, path, effects);
            }
        }

        var draw = description.DrawDescription;
        var transform = selectedIndex > 0 ? cameras[selectedIndex - 1].Entry : null;
        var x = transform?.X.GetValue(frame, length, fps) ?? 0;
        var y = transform?.Y.GetValue(frame, length, fps) ?? 0;
        var rotation = transform?.Rotation.GetValue(frame, length, fps) ?? 0;
        var scale = transform?.Scale.GetValue(frame, length, fps) ?? 100;
        var opacity = transform?.Opacity.GetValue(frame, length, fps) ?? 100;
        var resultDraw = draw with
        {
            Draw = new(draw.Draw.X + (float)x, draw.Draw.Y + (float)y, draw.Draw.Z),
            Rotation = new(draw.Rotation.X, draw.Rotation.Y, draw.Rotation.Z + (float)rotation),
            Zoom = draw.Zoom * (float)(scale / 100d),
            Opacity = draw.Opacity * (float)(opacity / 100d)
        };

        var currentDraw = resultDraw;
        var currentOutput = selectedIndex >= 0 ? GetCameraOutput(selectedIndex, description, resultDraw, out currentDraw) : input;

        if (cut is not null && effect.TransitionParameter is not null)
        {
            var before = GetCameraOutput(cut.BeforeCamera, description, resultDraw, out _);
            var after = GetCameraOutput(cut.AfterCamera, description, resultDraw, out _);
            if (before is not null && after is not null)
            {
                EnsureTransitionSource(cut, before, after);
                var transitionDescription = new TimelineItemSourceDescription(
                    description,
                    cut.LocalFrame,
                    cut.Length,
                    description.Layer);
                transitionSource!.Update(transitionDescription);
                processedOutput = transitionSource.Output;
                return currentDraw;
            }
        }

        processedOutput = currentOutput;
        return currentDraw;
    }

    private Vortice.Direct2D1.ID2D1Image? GetCameraOutput(
        int cameraIndex,
        EffectDescription description,
        DrawDescription draw,
        out DrawDescription outputDraw)
    {
        outputDraw = draw;
        if (cameraIndex < 0 || cameraIndex > cameras.Count) return input;
        if (cameraIndex == 0) return input;
        var cameraListIndex = cameraIndex - 1;
        var output = cameras[cameraListIndex].Source?.Output;
        if (output is null) return input;

        var chain = cameraChains[cameraListIndex];
        if (chain is null)
        {
            chain = new VideoEffectChainNode(devices);
            cameraChains[cameraListIndex] = chain;
        }
        chain.UpdateChain(cameras[cameraListIndex].Effects);
        chain.SetInput(output);
        outputDraw = chain.UpdateOutput(description, outputDraw);
        return chain.Output;
    }

    private void EnsureTransitionSource(CameraCut cut, Vortice.Direct2D1.ID2D1Image before, Vortice.Direct2D1.ID2D1Image after)
    {
        if (transitionSource is not null && transitionFrame == cut.Frame &&
            transitionType == effect.TransitionType && ReferenceEquals(transitionParameter, effect.TransitionParameter) &&
            ReferenceEquals(transitionBefore, before) && ReferenceEquals(transitionAfter, after))
            return;

        transitionSource?.Dispose();
        transitionSource = effect.TransitionParameter.CreateTransition(devices, before, after);
        transitionFrame = cut.Frame;
        transitionType = effect.TransitionType;
        transitionParameter = effect.TransitionParameter;
        transitionBefore = before;
        transitionAfter = after;
    }

    private CameraCut? FindTransition(int frame, int itemLength, int fps, int transitionLength)
    {
        if (transitionLength <= 0) return null;
        if (frame >= 0 && frame < transitionLength &&
            effect.TryGetIncomingCut(out var incomingBefore, out var incomingAfter) &&
            incomingBefore >= 0 && incomingAfter >= 0 &&
            incomingBefore <= cameras.Count && incomingAfter <= cameras.Count)
            return new CameraCut(0, incomingBefore, incomingAfter, 0, transitionLength, frame);

        if (effect.ActiveCamera.KeyFrames is null) return null;
        foreach (var keyFrame in effect.ActiveCamera.KeyFrames.Frames)
        {
            // Start at the camera cut itself; the incoming/right-hand item owns frame zero.
            var startFrame = keyFrame;
            var localFrame = frame - keyFrame;
            if (localFrame < 0 || localFrame >= transitionLength) continue;
            var before = (int)Math.Round(effect.ActiveCamera.GetValue(Math.Max(0, keyFrame - 1), itemLength, fps), MidpointRounding.AwayFromZero) - 1;
            var after = (int)Math.Round(effect.ActiveCamera.GetValue(keyFrame, itemLength, fps), MidpointRounding.AwayFromZero) - 1;
            if (before == after || before < 0 || after < 0 || before > cameras.Count || after > cameras.Count) continue;
            return new CameraCut(keyFrame, before, after, startFrame, transitionLength, localFrame);
        }
        return null;
    }

    public void ClearInput()
    {
        input = null;
        processedOutput = null;
        ReleaseTransitionSource();
        for (var i = 0; i < cameraChains.Count; i++) ReleaseCameraChain(i);
        for (var i = 0; i < cameras.Count; i++)
        {
            cameras[i].Source?.Dispose();
            var (entry, _, path, effects) = cameras[i];
            cameras[i] = (entry, null, path, effects);
        }
    }

    public void SetInput(Vortice.Direct2D1.ID2D1Image? input) => this.input = input;

    private void EnsureSourcesMatchEffect()
    {
        var entries = effect.Cameras;
        if (entries.Count == cameras.Count && entries.Select((entry, i) =>
                ReferenceEquals(entry, cameras[i].Entry) && entry.FilePath == cameras[i].FilePath &&
                ReferenceEquals(entry.Effects, cameras[i].Effects)).All(matches => matches))
            return;
        RebuildSources();
    }

    private void RebuildSources()
    {
        ReleaseTransitionSource();
        ReleaseSources();
        for (var i = 0; i < effect.Cameras.Count; i++)
        {
            var entry = effect.Cameras[i];
            IVideoFileSource? source = null;
            // Sources are opened only while selected or used by a transition.
            cameras.Add((entry, source, entry.FilePath, entry.Effects));
            cameraChains.Add(null);
        }
    }

    private void ReleaseSources()
    {
        var sources = cameras.Select(camera => camera.Source).ToArray();
        foreach (var chain in cameraChains) chain?.Dispose();
        cameras.Clear();
        cameraChains.Clear();
        foreach (var source in sources) source?.Dispose();
    }

    public void Dispose()
    {
        ReleaseTransitionSource();
        ReleaseSources();
        input = null;
    }

    private void ReleaseTransitionSource()
    {
        processedOutput = null;
        transitionSource?.Dispose();
        transitionSource = null;
        transitionFrame = -1;
        transitionBefore = null;
        transitionAfter = null;
        transitionParameter = null;
        transitionType = null;
    }

    private void ReleaseCameraChain(int index)
    {
        if (index < 0 || index >= cameraChains.Count) return;
        cameraChains[index]?.Dispose();
        cameraChains[index] = null;
    }
}
