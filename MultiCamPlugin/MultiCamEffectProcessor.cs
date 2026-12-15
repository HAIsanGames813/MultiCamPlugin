using System.Collections.Immutable;
using System.IO;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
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
    private readonly object processorLock = new();
    private readonly List<(CameraSourceEntry Entry, IVideoFileSource? Source, string FilePath, ImmutableList<IVideoEffect> Effects)> cameras = [];
    private readonly List<VideoEffectChainNode?> cameraChains = [];
    private VideoEffectChainNode? originalCameraChain;
    private Vortice.Direct2D1.ID2D1Image? input;
    private Vortice.Direct2D1.ID2D1Image? processedOutput;
    private ITransitionSource? transitionSource;
    private int transitionFrame = -1;
    private Type? transitionType;
    private ITransitionParameter? transitionParameter;
    private Vortice.Direct2D1.ID2D1Image? transitionBefore;
    private Vortice.Direct2D1.ID2D1Image? transitionAfter;
    private readonly List<IVideoEffectProcessor> groupSplitProcessors = [];
    private readonly List<AffineTransform2D> groupSplitTransforms = [];
    private readonly List<Opacity> groupSplitOpacities = [];
    private readonly List<Composite> groupSplitComposites = [];
    private ID2D1Image? groupSplitCompositeOutput;
    private bool groupSplitActive;
    private readonly List<VideoEffectChainNode?> placementEffectChains = [];
    private readonly List<AffineTransform2D> placementTransforms = [];
    private readonly List<Opacity> placementOpacities = [];
    private readonly List<Composite> placementComposites = [];
    private ID2D1Image? placementCompositeOutput;
    private Opacity? transparentOpacity;
    private ID2D1Image? transparentOutput;
    private bool multiScreenActive;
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
        lock (processorLock) return UpdateCore(description);
    }

    private DrawDescription UpdateCore(EffectDescription description)
    {
        transparentOutput?.Dispose();
        transparentOutput = null;
        processedOutput = null;
        groupSplitCompositeOutput?.Dispose();
        groupSplitCompositeOutput = null;
        var frame = description.ItemPosition.Frame;
        var length = description.ItemDuration.Frame;
        var fps = Math.Max(1, description.FPS);
        EnsureSourcesMatchEffect();
        var originalSourceTime = effect.OriginalVideoTiming?.GetSourceTime(description.ItemPosition, description.ItemDuration, fps)
            ?? description.ItemPosition.Time;
        if (effect.UseScreenSplit)
            return UpdateGroupSplit(description, originalSourceTime, frame, length, fps);
        if (effect.DisplayMode == MultiCamDisplayMode.MultiScreen)
            return UpdateMultiScreen(description, originalSourceTime, frame, length, fps);

        if (groupSplitActive) ClearGroupSplitInputs();
        if (multiScreenActive) ClearMultiScreenInputs();

        // Match YMM4 VideoItem's own ContentOffset and animated PlaybackRateMap calculation.
        selectedIndex = (int)Math.Round(effect.ActiveCamera.GetValue(frame, length, fps), MidpointRounding.AwayFromZero) - 1;
        // Camera 1 is the original item; each registered camera adds one index.
        // Therefore the last valid selector index is equal to Cameras.Count.
        if (selectedIndex < 0 || selectedIndex > cameras.Count) selectedIndex = 0;

        var transitionFrames = Math.Clamp((int)Math.Round(effect.TransitionDuration.GetValue(frame, length, fps) * fps), 0, fps * 10);
        var cut = FindTransition(frame, length, fps, transitionFrames);
        if (cut is null) ReleaseTransitionSource();
        // Stop decoding cameras outside the active cut. Only the selected camera and
        // the two inputs used by a transition are kept alive.
        for (var i = 0; i < cameras.Count; i++)
        {
            var cameraIndex = i + 1;
            var isActive = cameras[i].Entry.IsVisible && (cameraIndex == selectedIndex ||
                (cut is not null && (cameraIndex == cut.BeforeCamera || cameraIndex == cut.AfterCamera)));
            if (isActive)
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
        var transform = selectedIndex == 0
            ? effect.OriginalCameraSettings
            : selectedIndex > 0 ? cameras[selectedIndex - 1].Entry : null;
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
        var currentOutput = selectedIndex >= 0 && IsCameraVisible(selectedIndex)
            ? GetCameraOutput(selectedIndex, description, resultDraw, out currentDraw)
            : input is null ? null : GetTransparentOutput(input);

        if (cut is not null && effect.TransitionParameter is not null &&
            IsCameraVisible(cut.BeforeCamera) && IsCameraVisible(cut.AfterCamera))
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

    private DrawDescription UpdateGroupSplit(EffectDescription description, TimeSpan originalSourceTime, int frame, int length, int fps)
    {
        if (multiScreenActive) ClearMultiScreenInputs();
        groupSplitActive = true;
        var requestedCameraCount = GetGroupSplitCount(frame, length, fps);
        var sourceCount = Math.Min(requestedCameraCount, cameras.Count + 1);
        EnsureGroupSplitComponents(sourceCount);

        for (var i = 0; i < cameras.Count; i++)
        {
            if (i + 1 < sourceCount && cameras[i].Entry.IsVisible)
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

        var baseDraw = description.DrawDescription;
        if (sourceCount == 0 || input is null)
        {
            processedOutput = input;
            return baseDraw;
        }

        EnsureGroupSplitComposites(sourceCount);
        var baseTransform = GetDrawTransform(baseDraw);
        if (!Matrix3x2.Invert(baseTransform, out var inverseBaseTransform))
        {
            processedOutput = input;
            return baseDraw;
        }

        ID2D1Image? compositeImage = null;
        for (var cameraIndex = 0; cameraIndex < sourceCount; cameraIndex++)
        {
            if (!IsCameraVisible(cameraIndex))
            {
                groupSplitProcessors[cameraIndex].ClearInput();
                groupSplitTransforms[cameraIndex].SetInput(0, null, true);
                groupSplitOpacities[cameraIndex].SetInput(0, null, true);
                continue;
            }
            var cameraDraw = GetCameraDraw(cameraIndex, baseDraw, frame, length, fps);
            var cameraOutput = GetCameraOutput(cameraIndex, description, cameraDraw, out cameraDraw);
            var splitProcessor = groupSplitProcessors[cameraIndex];
            splitProcessor.SetInput(cameraOutput);
            var splitDescription = new EffectDescription(description, cameraDraw,
                description.InputIndex, description.InputCount, cameraIndex, requestedCameraCount);
            var splitDraw = splitProcessor.Update(splitDescription);

            var transform = groupSplitTransforms[cameraIndex];
            transform.SetInput(0, splitProcessor.Output, true);
            transform.TransformMatrix = GetDrawTransform(splitDraw) * inverseBaseTransform;
            var opacity = groupSplitOpacities[cameraIndex];
            using (var transformed = transform.Output)
                opacity.SetInput(0, transformed, true);
            opacity.Value = baseDraw.Opacity == 0 ? 0 : (float)Math.Clamp(splitDraw.Opacity / baseDraw.Opacity, 0, 1);

            if (compositeImage is null)
            {
                compositeImage = opacity.Output;
                continue;
            }

            var composite = groupSplitComposites[cameraIndex - 1];
            composite.Mode = CompositeMode.SourceOver;
            composite.SetInput(0, compositeImage, true);
            using (var foreground = opacity.Output)
                composite.SetInput(1, foreground, true);
            compositeImage?.Dispose();
            compositeImage = composite.Output;
        }

        for (var cameraIndex = sourceCount; cameraIndex < groupSplitProcessors.Count; cameraIndex++)
        {
            groupSplitProcessors[cameraIndex].ClearInput();
            groupSplitTransforms[cameraIndex].SetInput(0, null, true);
            groupSplitOpacities[cameraIndex].SetInput(0, null, true);
        }

        groupSplitCompositeOutput = compositeImage ?? GetTransparentOutput(input);
        processedOutput = groupSplitCompositeOutput;
        return baseDraw;
    }

    private int GetGroupSplitCount(int frame, int length, int fps)
        => effect.GetScreenSplitCameraCount(frame, length, fps);

    private DrawDescription UpdateMultiScreen(EffectDescription description, TimeSpan originalSourceTime, int frame, int length, int fps)
    {
        if (groupSplitActive) ClearGroupSplitInputs();
        multiScreenActive = true;
        var placements = effect.MultiScreenPlacements;
        var visibleCameraIndexes = placements.Where(placement => placement.IsVisible)
            .Select(placement => effect.ResolveCameraIndex(placement.CameraId))
            .Where(index => index >= 0 && index <= cameras.Count && IsCameraVisible(index))
            .ToHashSet();

        for (var i = 0; i < cameras.Count; i++)
        {
            if (visibleCameraIndexes.Contains(i + 1))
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

        placementCompositeOutput?.Dispose();
        placementCompositeOutput = null;
        var baseDraw = description.DrawDescription;
        if (input is null)
        {
            ClearUnusedPlacementComponents(0);
            processedOutput = input;
            return baseDraw;
        }

        EnsurePlacementComponents(placements.Count);
        var baseTransform = GetDrawTransform(baseDraw);
        if (!Matrix3x2.Invert(baseTransform, out var inverseBaseTransform))
        {
            processedOutput = input;
            return baseDraw;
        }

        ID2D1Image? compositeImage = null;
        var cameraOutputCache = new Dictionary<int, (ID2D1Image? Output, DrawDescription Draw)>();
        for (var i = 0; i < placements.Count; i++)
        {
            var placement = placements[i];
            var cameraIndex = effect.ResolveCameraIndex(placement.CameraId);
            if (!placement.IsVisible || cameraIndex < 0 || cameraIndex > cameras.Count || !IsCameraVisible(cameraIndex))
            {
                ClearPlacementComponent(i);
                continue;
            }

            if (!cameraOutputCache.TryGetValue(cameraIndex, out var cachedCamera))
            {
                var newCameraDraw = GetCameraDraw(cameraIndex, baseDraw, frame, length, fps);
                var newCameraOutput = GetCameraOutput(cameraIndex, description, newCameraDraw, out newCameraDraw);
                cachedCamera = (newCameraOutput, newCameraDraw);
                cameraOutputCache.Add(cameraIndex, cachedCamera);
            }
            var cameraDraw = cachedCamera.Draw;
            var cameraOutput = cachedCamera.Output;
            var x = placement.X.GetValue(frame, length, fps);
            var y = placement.Y.GetValue(frame, length, fps);
            var rotation = placement.Rotation.GetValue(frame, length, fps);
            var scale = placement.Scale.GetValue(frame, length, fps);
            var opacityValue = placement.Opacity.GetValue(frame, length, fps);
            var placementDraw = cameraDraw with
            {
                Draw = new(cameraDraw.Draw.X + (float)x, cameraDraw.Draw.Y + (float)y, cameraDraw.Draw.Z),
                Rotation = new(cameraDraw.Rotation.X, cameraDraw.Rotation.Y, cameraDraw.Rotation.Z + (float)rotation),
                Zoom = cameraDraw.Zoom * (float)(scale / 100d),
                Opacity = cameraDraw.Opacity * (float)(opacityValue / 100d)
            };

            var chain = placementEffectChains[i] ??= new VideoEffectChainNode(devices);
            chain.UpdateChain(placement.Effects);
            chain.SetInput(cameraOutput);
            placementDraw = chain.UpdateOutput(description, placementDraw);

            var transform = placementTransforms[i];
            transform.SetInput(0, chain.Output, true);
            transform.TransformMatrix = GetDrawTransform(placementDraw) * inverseBaseTransform;
            var opacity = placementOpacities[i];
            using (var transformed = transform.Output)
                opacity.SetInput(0, transformed, true);
            opacity.Value = baseDraw.Opacity == 0 ? 0 : (float)Math.Clamp(placementDraw.Opacity / baseDraw.Opacity, 0, 1);

            if (compositeImage is null)
            {
                compositeImage = opacity.Output;
                continue;
            }

            var composite = placementComposites[i];
            composite.Mode = CompositeMode.SourceOver;
            composite.SetInput(0, compositeImage, true);
            using (var foreground = opacity.Output)
                composite.SetInput(1, foreground, true);
            compositeImage.Dispose();
            compositeImage = composite.Output;
        }

        ClearUnusedPlacementComponents(placements.Count);
        placementCompositeOutput = compositeImage;
        processedOutput = placementCompositeOutput ?? GetTransparentOutput(input);
        return baseDraw;
    }

    private bool IsCameraVisible(int cameraIndex) => cameraIndex == 0
        ? effect.OriginalCameraSettings.IsVisible
        : cameraIndex > 0 && cameraIndex <= cameras.Count && cameras[cameraIndex - 1].Entry.IsVisible;

    private ID2D1Image GetTransparentOutput(ID2D1Image source)
    {
        transparentOpacity ??= new Opacity(devices.DeviceContext);
        transparentOpacity.SetInput(0, source, true);
        transparentOpacity.Value = 0;
        transparentOutput = transparentOpacity.Output;
        return transparentOutput;
    }

    private void EnsurePlacementComponents(int count)
    {
        while (placementEffectChains.Count < count) placementEffectChains.Add(null);
        while (placementTransforms.Count < count) placementTransforms.Add(new AffineTransform2D(devices.DeviceContext));
        while (placementOpacities.Count < count) placementOpacities.Add(new Opacity(devices.DeviceContext));
        while (placementComposites.Count < count) placementComposites.Add(new Composite(devices.DeviceContext) { Mode = CompositeMode.SourceOver });
    }

    private void ClearPlacementComponent(int index)
    {
        if (index < placementEffectChains.Count && placementEffectChains[index] is { } chain)
        {
            chain.ClearInput();
            chain.Dispose();
            placementEffectChains[index] = null;
        }
        if (index < placementTransforms.Count) placementTransforms[index].SetInput(0, null, true);
        if (index < placementOpacities.Count) placementOpacities[index].SetInput(0, null, true);
        if (index < placementComposites.Count)
        {
            placementComposites[index].SetInput(0, null, true);
            placementComposites[index].SetInput(1, null, true);
        }
    }

    private void ClearUnusedPlacementComponents(int usedCount)
    {
        for (var index = usedCount; index < placementEffectChains.Count; index++) ClearPlacementComponent(index);
    }

    private void ClearMultiScreenInputs()
    {
        placementCompositeOutput?.Dispose();
        placementCompositeOutput = null;
        for (var i = 0; i < placementEffectChains.Count; i++) ClearPlacementComponent(i);
        multiScreenActive = false;
    }

    private DrawDescription GetCameraDraw(int cameraIndex, DrawDescription draw, int frame, int length, int fps)
    {
        var transform = cameraIndex == 0 ? effect.OriginalCameraSettings : cameras[cameraIndex - 1].Entry;
        var x = transform.X.GetValue(frame, length, fps);
        var y = transform.Y.GetValue(frame, length, fps);
        var rotation = transform.Rotation.GetValue(frame, length, fps);
        var scale = transform.Scale.GetValue(frame, length, fps);
        var opacity = transform.Opacity.GetValue(frame, length, fps);
        return draw with
        {
            Draw = new(draw.Draw.X + (float)x, draw.Draw.Y + (float)y, draw.Draw.Z),
            Rotation = new(draw.Rotation.X, draw.Rotation.Y, draw.Rotation.Z + (float)rotation),
            Zoom = draw.Zoom * (float)(scale / 100d),
            Opacity = draw.Opacity * (opacity / 100d)
        };
    }

    private static Matrix3x2 GetDrawTransform(DrawDescription draw)
    {
        var transform = draw.Invert ? Matrix3x2.CreateScale(-1, 1, draw.CenterPoint) : Matrix3x2.Identity;
        transform *= Matrix3x2.CreateScale(draw.Zoom);
        transform *= Matrix3x2.CreateRotation(draw.Rotation.Z * MathF.PI / 180f);
        transform *= Matrix3x2.CreateTranslation(draw.Draw.X, draw.Draw.Y);
        return transform;
    }

    private void EnsureGroupSplitComponents(int count)
    {
        while (groupSplitProcessors.Count < count)
        {
            groupSplitProcessors.Add(effect.GroupSplitSettings.CreateVideoEffect(devices));
            groupSplitTransforms.Add(new AffineTransform2D(devices.DeviceContext));
            groupSplitOpacities.Add(new Opacity(devices.DeviceContext));
        }
    }

    private void EnsureGroupSplitComposites(int sourceCount)
    {
        while (groupSplitComposites.Count < sourceCount - 1)
            groupSplitComposites.Add(new Composite(devices.DeviceContext) { Mode = CompositeMode.SourceOver });
    }

    private void ClearGroupSplitInputs()
    {
        for (var i = 0; i < groupSplitProcessors.Count; i++)
        {
            groupSplitProcessors[i].ClearInput();
            groupSplitTransforms[i].SetInput(0, null, true);
            groupSplitOpacities[i].SetInput(0, null, true);
        }
        foreach (var composite in groupSplitComposites)
        {
            composite.SetInput(0, null, true);
            composite.SetInput(1, null, true);
        }
        groupSplitCompositeOutput?.Dispose();
        groupSplitCompositeOutput = null;
        groupSplitActive = false;
    }

    private Vortice.Direct2D1.ID2D1Image? GetCameraOutput(
        int cameraIndex,
        EffectDescription description,
        DrawDescription draw,
        out DrawDescription outputDraw)
    {
        outputDraw = draw;
        if (cameraIndex < 0 || cameraIndex > cameras.Count) return input;
        if (cameraIndex == 0)
        {
            if (input is null) return null;
            originalCameraChain ??= new VideoEffectChainNode(devices);
            originalCameraChain.UpdateChain(effect.OriginalCameraSettings.Effects);
            originalCameraChain.SetInput(input);
            outputDraw = originalCameraChain.UpdateOutput(description, outputDraw);
            return originalCameraChain.Output;
        }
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
        lock (processorLock) ClearInputCore();
    }

    private void ClearInputCore()
    {
        input = null;
        processedOutput = null;
        ClearGroupSplitInputs();
        ClearMultiScreenInputs();
        originalCameraChain?.ClearInput();
        ReleaseTransitionSource();
        for (var i = 0; i < cameraChains.Count; i++) ReleaseCameraChain(i);
        for (var i = 0; i < cameras.Count; i++)
        {
            cameras[i].Source?.Dispose();
            var (entry, _, path, effects) = cameras[i];
            cameras[i] = (entry, null, path, effects);
        }
    }

    public void SetInput(Vortice.Direct2D1.ID2D1Image? input)
    {
        lock (processorLock) this.input = input;
    }

    private void EnsureSourcesMatchEffect()
    {
        var entries = effect.Cameras;
        if (entries.Count == cameras.Count)
        {
            var matches = true;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var current = cameras[i];
                if (ReferenceEquals(entry, current.Entry) && entry.FilePath == current.FilePath &&
                    ReferenceEquals(entry.Effects, current.Effects)) continue;
                matches = false;
                break;
            }
            if (matches) return;
        }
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
        lock (processorLock) DisposeCore();
    }

    private void DisposeCore()
    {
        ClearGroupSplitInputs();
        foreach (var processor in groupSplitProcessors) processor.Dispose();
        foreach (var transform in groupSplitTransforms) transform.Dispose();
        foreach (var opacity in groupSplitOpacities) opacity.Dispose();
        foreach (var composite in groupSplitComposites) composite.Dispose();
        ClearMultiScreenInputs();
        foreach (var transform in placementTransforms) transform.Dispose();
        foreach (var opacity in placementOpacities) opacity.Dispose();
        foreach (var composite in placementComposites) composite.Dispose();
        transparentOutput?.Dispose();
        transparentOutput = null;
        transparentOpacity?.SetInput(0, null, true);
        transparentOpacity?.Dispose();
        transparentOpacity = null;
        originalCameraChain?.Dispose();
        originalCameraChain = null;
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
