using System.Collections.Immutable;
using System.IO;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Audio;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Plugin.FileSource;

namespace MultiCamPlugin;

internal sealed class MultiCamAudioEffectProcessor : AudioEffectProcessorBase
{
    private const int ProcessingBlockFrames = 480;
    private readonly MultiCamAudioEffect effect;
    private readonly TimeSpan duration;
    private readonly int fps;
    private IAudioFileSource? activeSource;
    private CameraAudioSourceStream? cameraSourceStream;
    private IAudioStream? activeAudioStream;
    private readonly List<IAudioEffectProcessor> activeAudioEffects = [];
    private readonly List<IAudioEffectProcessor> originalAudioEffects = [];
    private IAudioStream? originalAudioStream;
    private ImmutableList<IAudioEffect>? originalEffectList;
    private readonly Dictionary<int, SplitCameraAudioRuntime> splitAudioSources = [];
    private readonly Dictionary<Guid, MultiScreenPlacementAudioRuntime> multiScreenAudioSources = [];
    private float[] splitAudioBuffer = [];
    private ImmutableList<IAudioEffect>? activeEffectList;
    private int activeIndex = -1;
    private int activeTrackIndex = -1;
    private string? activeFilePath;
    private bool originalInputNeedsSeek = true;

    public override int Hz => Input?.Hz ?? activeSource?.Hz ?? 48000;
    public override long Duration => (long)(duration.TotalSeconds * Hz) * 2;

    public MultiCamAudioEffectProcessor(MultiCamAudioEffect effect, TimeSpan duration, int fps)
    {
        this.effect = effect;
        this.duration = duration;
        this.fps = Math.Max(1, fps);
    }

    protected override void seek(long position)
    {
        originalInputNeedsSeek = true;
        if (activeAudioStream is not null)
            activeAudioStream.Seek(position);
        if (originalAudioStream is not null)
            originalAudioStream.Seek(position);
        foreach (var source in splitAudioSources.Values)
            source.Stream?.Seek(position);
    }

    protected override int read(float[] destBuffer, int offset, int count)
    {
        Array.Clear(destBuffer, offset, count);
        if (count < 2) return count;

        var cameras = effect.LinkedVideoEffect?.Cameras ?? effect.Cameras;
        var videoEffect = effect.LinkedVideoEffect;
        if (videoEffect?.UseScreenSplit == true)
        {
            ReleaseMultiScreenAudioSources();
            ReleaseActiveSource();
            return ReadSplitAudio(destBuffer, offset, count, cameras, videoEffect);
        }
        if (videoEffect?.DisplayMode == MultiCamDisplayMode.MultiScreen)
        {
            ReleaseActiveSource();
            ReleaseOriginalAudioEffects();
            ReleaseSplitAudioSources();
            return ReadMultiScreenAudio(destBuffer, offset, count, cameras, videoEffect);
        }
        ReleaseMultiScreenAudioSources();
        ReleaseOriginalAudioEffects();
        ReleaseSplitAudioSources();
        var cameraSelector = effect.LinkedVideoEffect?.ActiveCamera ?? effect.ActiveCamera;
        var durationFrames = Math.Max(1, (int)Math.Round(duration.TotalSeconds * fps));
        var written = 0;

        while (written + 1 < count)
        {
            var outputPosition = Position + written;
            var frame = (int)Math.Floor(outputPosition / (2d * Hz) * fps);
            var cameraNumber = (int)Math.Round(cameraSelector.GetValue(frame, durationFrames, fps), MidpointRounding.AwayFromZero);
            var blockCount = Math.Min(ProcessingBlockFrames, (count - written) / 2) * 2;

            if (cameraNumber == 1)
            {
                ReleaseActiveSource();
                if (videoEffect?.OriginalCameraSettings.IsVisible == false)
                {
                    written += blockCount;
                    originalInputNeedsSeek = true;
                    continue;
                }
                EnsureOriginalAudioEffects();
                var originalStream = originalAudioStream ?? Input;
                if (originalStream is not null && (originalInputNeedsSeek || originalStream.Position != outputPosition))
                {
                    originalStream.Seek(outputPosition);
                    originalInputNeedsSeek = false;
                }
                var read = originalStream?.Read(destBuffer, offset + written, blockCount) ?? 0;
                if (read < blockCount) Array.Clear(destBuffer, offset + written + Math.Max(0, read), blockCount - Math.Max(0, read));
                ApplyVolume(destBuffer, offset + written, Math.Max(0, read),
                    videoEffect?.OriginalCameraSettings.CameraVolume ?? new Animation(100, 0, 10000), outputPosition);
                originalInputNeedsSeek = false;
                written += blockCount;
                continue;
            }

            originalInputNeedsSeek = true;
            ReleaseOriginalAudioEffects();
            var cameraIndex = cameraNumber - 2;
            if (cameraIndex < 0 || cameraIndex >= cameras.Count)
            {
                ReleaseActiveSource();
                written += blockCount;
                continue;
            }

            var entry = cameras[cameraIndex];
            if (!entry.IsVisible)
            {
                ReleaseActiveSource();
                written += blockCount;
                continue;
            }
            // Read gain from the same entry used to select the media source. This
            // keeps list index, audio track, effects, and per-camera volume aligned.
            var cameraVolume = entry.CameraVolume;
            var staticVolume = cameraVolume.AnimationType == AnimationType.なし;
            var volume = staticVolume
                ? (float)((cameraVolume.Values.FirstOrDefault()?.Value ?? cameraVolume.DefaultValue) / 100d)
                : 1f;
            if (staticVolume && volume <= 0f)
            {
                ReleaseActiveSource();
                written += blockCount;
                continue;
            }

            EnsureSource(cameraIndex, entry, outputPosition);
            if (activeAudioStream is null)
            {
                written += blockCount;
                continue;
            }

            if (activeAudioStream.Position != outputPosition)
                activeAudioStream.Seek(outputPosition);
            var actualRead = activeAudioStream.Read(destBuffer, offset + written, blockCount);
            if (actualRead < blockCount)
                Array.Clear(destBuffer, offset + written + Math.Max(0, actualRead), blockCount - Math.Max(0, actualRead));

            if (staticVolume)
            {
                for (var sample = 0; sample + 1 < actualRead; sample += 2)
                {
                    var sampleIndex = offset + written + sample;
                    destBuffer[sampleIndex] *= volume;
                    destBuffer[sampleIndex + 1] *= volume;
                }
            }
            else
            {
                // Match YMM4's built-in VolumeEffect sample clock for animated values.
                var totalFrames = Math.Max(1L, (long)(duration.TotalSeconds * Hz));
                for (var sample = 0; sample + 1 < actualRead; sample += 2)
                {
                    var animationFrame = (outputPosition + sample) / 2;
                    var gain = (float)(cameraVolume.GetValue(animationFrame, totalFrames, Hz) / 100d);
                    var sampleIndex = offset + written + sample;
                    destBuffer[sampleIndex] *= gain;
                    destBuffer[sampleIndex + 1] *= gain;
                }
            }

            written += blockCount;
        }

        return count;
    }

    private int ReadSplitAudio(float[] destBuffer, int offset, int count,
        ImmutableList<CameraSourceEntry> cameras, MultiCamEffect videoEffect)
    {
        var frame = (int)Math.Floor(Position / (2d * Hz) * fps);
        var requestedCount = videoEffect.GetScreenSplitCameraCount(frame,
            Math.Max(1, (int)Math.Round(duration.TotalSeconds * fps)), fps);
        var cameraCount = Math.Min(requestedCount, cameras.Count + 1);
        return ReadCameraMix(destBuffer, offset, count, cameras, videoEffect,
            Enumerable.Range(0, cameraCount).Where(index => videoEffect.GetCameraSettings(index)?.IsVisible != false).ToArray());
    }

    private int ReadMultiScreenAudio(float[] destBuffer, int offset, int count,
        ImmutableList<CameraSourceEntry> cameras, MultiCamEffect videoEffect)
    {
        Array.Clear(destBuffer, offset, count);
        var placements = videoEffect.MultiScreenPlacements
            .Where(placement => placement.IsVisible && videoEffect.GetCameraSettings(videoEffect.ResolveCameraIndex(placement.CameraId))?.IsVisible != false)
            .GroupBy(placement => placement.CameraId)
            .SelectMany(group => group.Any(placement => placement.AudioEffects.Any(audioEffect => audioEffect.IsEnabled))
                ? group
                : group.Take(1))
            .ToArray();
        var activePlacementIds = placements.Select(placement => placement.Id).ToHashSet();
        foreach (var id in multiScreenAudioSources.Keys.Where(id => !activePlacementIds.Contains(id)).ToArray())
        {
            multiScreenAudioSources[id].Dispose();
            multiScreenAudioSources.Remove(id);
        }

        var written = 0;
        while (written + 1 < count)
        {
            var outputPosition = Position + written;
            var blockCount = Math.Min(ProcessingBlockFrames, (count - written) / 2) * 2;
            foreach (var placement in placements)
            {
                var cameraIndex = videoEffect.ResolveCameraIndex(placement.CameraId);
                var entry = videoEffect.GetCameraSettings(cameraIndex);
                if (cameraIndex < 0 || entry is null || !entry.IsVisible) continue;

                var runtime = EnsureMultiScreenPlacementAudioSource(placement, entry, outputPosition);
                if (runtime?.Stream is null) continue;
                if (splitAudioBuffer.Length < blockCount) Array.Resize(ref splitAudioBuffer, blockCount);
                Array.Clear(splitAudioBuffer, 0, blockCount);
                var sourceStream = runtime.Stream;
                if (sourceStream.Position != outputPosition) sourceStream.Seek(outputPosition);
                var actualRead = sourceStream.Read(splitAudioBuffer, 0, blockCount);
                var volume = entry.CameraVolume;
                var totalFrames = Math.Max(1L, (long)(duration.TotalSeconds * Hz));
                for (var sample = 0; sample + 1 < actualRead; sample += 2)
                {
                    var animationFrame = (outputPosition + sample) / 2;
                    var gain = (float)(volume.GetValue(animationFrame, totalFrames, Hz) / 100d);
                    var destinationIndex = offset + written + sample;
                    destBuffer[destinationIndex] += splitAudioBuffer[sample] * gain;
                    destBuffer[destinationIndex + 1] += splitAudioBuffer[sample + 1] * gain;
                }
            }
            written += blockCount;
        }
        return count;
    }

    private MultiScreenPlacementAudioRuntime? EnsureMultiScreenPlacementAudioSource(
        MultiScreenPlacementEntry placement, CameraSourceEntry entry, long outputPosition)
    {
        if (multiScreenAudioSources.TryGetValue(placement.Id, out var current) && current.Matches(placement, entry)) return current;
        current?.Dispose();
        multiScreenAudioSources.Remove(placement.Id);
        if (!File.Exists(entry.FilePath)) return null;
        try
        {
            var replacement = new MultiScreenPlacementAudioRuntime(placement, entry, effect, duration, fps, Hz);
            multiScreenAudioSources[placement.Id] = replacement;
            replacement.Stream?.Seek(outputPosition);
            return replacement;
        }
        catch
        {
            return null;
        }
    }

    private int ReadCameraMix(float[] destBuffer, int offset, int count,
        ImmutableList<CameraSourceEntry> cameras, MultiCamEffect videoEffect, int[] cameraIndexes)
    {
        Array.Clear(destBuffer, offset, count);
        var includesOriginal = cameraIndexes.Contains(0);
        if (!includesOriginal) ReleaseOriginalAudioEffects();
        var usedExternalIndexes = cameraIndexes.Where(index => index > 0).Select(index => index - 1).ToHashSet();
        var written = 0;
        while (written + 1 < count)
        {
            var outputPosition = Position + written;
            var blockCount = Math.Min(ProcessingBlockFrames, (count - written) / 2) * 2;

            if (includesOriginal)
            {
                EnsureOriginalAudioEffects();
                var originalStream = originalAudioStream ?? Input;
                if (originalStream is not null)
                {
                    if (originalInputNeedsSeek || originalStream.Position != outputPosition) originalStream.Seek(outputPosition);
                    var read = originalStream.Read(destBuffer, offset + written, blockCount);
                    if (read < blockCount)
                        Array.Clear(destBuffer, offset + written + Math.Max(0, read), blockCount - Math.Max(0, read));
                    ApplyVolume(destBuffer, offset + written, Math.Max(0, read), videoEffect.OriginalCameraSettings.CameraVolume, outputPosition);
                }
                originalInputNeedsSeek = false;
            }
            else
            {
                originalInputNeedsSeek = true;
            }

            foreach (var cameraIndex in usedExternalIndexes)
            {
                if (cameraIndex < 0 || cameraIndex >= cameras.Count) continue;
                var entry = cameras[cameraIndex];
                var runtime = EnsureSplitAudioSource(cameraIndex, entry, outputPosition);
                if (runtime?.Stream is null) continue;

                if (splitAudioBuffer.Length < blockCount) Array.Resize(ref splitAudioBuffer, blockCount);
                Array.Clear(splitAudioBuffer, 0, blockCount);
                var sourceStream = runtime.Stream;
                if (sourceStream.Position != outputPosition) sourceStream.Seek(outputPosition);
                var actualRead = sourceStream.Read(splitAudioBuffer, 0, blockCount);
                var volume = entry.CameraVolume;
                var totalFrames = Math.Max(1L, (long)(duration.TotalSeconds * Hz));
                for (var sample = 0; sample + 1 < actualRead; sample += 2)
                {
                    var animationFrame = (outputPosition + sample) / 2;
                    var gain = (float)(volume.GetValue(animationFrame, totalFrames, Hz) / 100d);
                    var destinationIndex = offset + written + sample;
                    destBuffer[destinationIndex] += splitAudioBuffer[sample] * gain;
                    destBuffer[destinationIndex + 1] += splitAudioBuffer[sample + 1] * gain;
                }
            }

            foreach (var index in splitAudioSources.Keys.Where(index => !usedExternalIndexes.Contains(index)).ToArray())
            {
                splitAudioSources[index].Dispose();
                splitAudioSources.Remove(index);
            }

            written += blockCount;
        }
        return count;
    }

    private SplitCameraAudioRuntime? EnsureSplitAudioSource(int index, CameraSourceEntry entry, long outputPosition)
    {
        if (splitAudioSources.TryGetValue(index, out var current) && current.Matches(entry)) return current;
        current?.Dispose();
        splitAudioSources.Remove(index);
        if (!File.Exists(entry.FilePath)) return null;
        try
        {
            var replacement = new SplitCameraAudioRuntime(entry, effect, duration, fps, Hz);
            splitAudioSources[index] = replacement;
            if (replacement.Stream is { } stream) stream.Seek(outputPosition);
            return replacement;
        }
        catch
        {
            return null;
        }
    }

    private void EnsureOriginalAudioEffects()
    {
        var effects = effect.LinkedVideoEffect?.OriginalCameraSettings.AudioEffects ?? ImmutableList<IAudioEffect>.Empty;
        if (ReferenceEquals(originalEffectList, effects) && originalAudioStream is not null) return;
        ReleaseOriginalAudioEffects();
        originalEffectList = effects;
        IAudioStream? stream = Input;
        if (stream is null) return;

        foreach (var audioEffect in effects.Where(candidate => candidate.IsEnabled))
        {
#if NET11_0_OR_GREATER
            var processor = audioEffect.CreateAudioEffect(duration, fps);
#else
            var processor = audioEffect.CreateAudioEffect(duration);
#endif
            if (processor is null) continue;
            processor.Input = stream;
            originalAudioEffects.Add(processor);
            stream = processor;
        }
        originalAudioStream = stream;
    }

    private void ReleaseOriginalAudioEffects()
    {
        for (var index = originalAudioEffects.Count - 1; index >= 0; index--)
            originalAudioEffects[index].Dispose();
        originalAudioEffects.Clear();
        originalAudioStream = null;
        originalEffectList = null;
    }

    private void ApplyVolume(float[] buffer, int offset, int sampleCount, Animation volume, long outputPosition)
    {
        var totalFrames = Math.Max(1L, (long)(duration.TotalSeconds * Hz));
        for (var sample = 0; sample + 1 < sampleCount; sample += 2)
        {
            var animationFrame = (outputPosition + sample) / 2;
            var gain = (float)(volume.GetValue(animationFrame, totalFrames, Hz) / 100d);
            buffer[offset + sample] *= gain;
            buffer[offset + sample + 1] *= gain;
        }
    }

    private void ReleaseSplitAudioSources()
    {
        if (splitAudioSources.Count == 0 && splitAudioBuffer.Length == 0) return;
        foreach (var source in splitAudioSources.Values) source.Dispose();
        splitAudioSources.Clear();
        splitAudioBuffer = [];
    }

    private void ReleaseMultiScreenAudioSources()
    {
        foreach (var source in multiScreenAudioSources.Values) source.Dispose();
        multiScreenAudioSources.Clear();
    }

    private void EnsureSource(int index, CameraSourceEntry entry, long outputPosition)
    {
        if (activeIndex == index && activeFilePath == entry.FilePath && activeTrackIndex == entry.AudioTrackIndex &&
            ReferenceEquals(activeEffectList, entry.AudioEffects) && activeAudioStream is not null)
            return;

        ReleaseActiveSource();
        activeIndex = index;
        activeFilePath = entry.FilePath;
        activeTrackIndex = entry.AudioTrackIndex;
        activeEffectList = entry.AudioEffects;
        if (!File.Exists(entry.FilePath)) return;

        activeSource = AudioFileSourceFactory.Create(entry.FilePath, entry.AudioTrackIndex);
        if (activeSource is null) return;

        cameraSourceStream = new CameraAudioSourceStream(activeSource, effect, entry, duration, fps, Hz);
        IAudioStream stream = cameraSourceStream;
        foreach (var audioEffect in entry.AudioEffects.Where(candidate => candidate.IsEnabled))
        {
#if NET11_0_OR_GREATER
            var processor = audioEffect.CreateAudioEffect(duration, fps);
#else
            var processor = audioEffect.CreateAudioEffect(duration);
#endif
            if (processor is null) continue;
            processor.Input = stream;
            activeAudioEffects.Add(processor);
            stream = processor;
        }
        activeAudioStream = stream;
        activeAudioStream.Seek(outputPosition);
    }

    private void ReleaseActiveSource()
    {
        for (var index = activeAudioEffects.Count - 1; index >= 0; index--)
            activeAudioEffects[index].Dispose();
        activeAudioEffects.Clear();
        activeAudioStream = null;
        cameraSourceStream?.Dispose();
        cameraSourceStream = null;
        activeSource?.Dispose();
        activeSource = null;
        activeEffectList = null;
        activeFilePath = null;
        activeIndex = -1;
        activeTrackIndex = -1;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseActiveSource();
            ReleaseOriginalAudioEffects();
            ReleaseSplitAudioSources();
            ReleaseMultiScreenAudioSources();
        }
        base.Dispose(disposing);
    }

    private sealed class SplitCameraAudioRuntime : IDisposable
    {
        private readonly CameraSourceEntry entry;
        private readonly IAudioFileSource source;
        private readonly CameraAudioSourceStream sourceStream;
        private readonly List<IAudioEffectProcessor> effects = [];
        private readonly ImmutableList<IAudioEffect> effectList;

        public IAudioStream? Stream { get; private set; }

        public SplitCameraAudioRuntime(CameraSourceEntry entry, MultiCamAudioEffect effect, TimeSpan duration, int fps, int outputHz)
        {
            this.entry = entry;
            effectList = entry.AudioEffects;
            source = AudioFileSourceFactory.Create(entry.FilePath, entry.AudioTrackIndex)
                ?? throw new InvalidOperationException("カメラ音声を読み込めません。");
            sourceStream = new CameraAudioSourceStream(source, effect, entry, duration, fps, outputHz);
            IAudioStream current = sourceStream;
            foreach (var audioEffect in effectList.Where(candidate => candidate.IsEnabled))
            {
#if NET11_0_OR_GREATER
                var processor = audioEffect.CreateAudioEffect(duration, fps);
#else
                var processor = audioEffect.CreateAudioEffect(duration);
#endif
                if (processor is null) continue;
                processor.Input = current;
                effects.Add(processor);
                current = processor;
            }
            Stream = current;
        }

        public bool Matches(CameraSourceEntry candidate) =>
            entry.FilePath.Equals(candidate.FilePath, StringComparison.OrdinalIgnoreCase) &&
             entry.AudioTrackIndex == candidate.AudioTrackIndex &&
             ReferenceEquals(effectList, candidate.AudioEffects);

        public void Dispose()
        {
            for (var i = effects.Count - 1; i >= 0; i--) effects[i].Dispose();
            effects.Clear();
            Stream = null;
            sourceStream.Dispose();
            source.Dispose();
        }
    }

    private sealed class MultiScreenPlacementAudioRuntime : IDisposable
    {
        private readonly string filePath;
        private readonly int trackIndex;
        private readonly ImmutableList<IAudioEffect> cameraEffects;
        private readonly ImmutableList<IAudioEffect> placementEffects;
        private readonly IAudioFileSource source;
        private readonly CameraAudioSourceStream sourceStream;
        private readonly List<IAudioEffectProcessor> processors = [];

        public IAudioStream? Stream { get; private set; }

        public MultiScreenPlacementAudioRuntime(
            MultiScreenPlacementEntry placement,
            CameraSourceEntry camera,
            MultiCamAudioEffect effect,
            TimeSpan duration,
            int fps,
            int outputHz)
        {
            filePath = camera.FilePath;
            trackIndex = camera.AudioTrackIndex;
            cameraEffects = camera.AudioEffects;
            placementEffects = placement.AudioEffects;
            source = AudioFileSourceFactory.Create(filePath, trackIndex)
                ?? throw new InvalidOperationException("配置カメラの音声を読み込めません。");

            sourceStream = new CameraAudioSourceStream(source, effect, camera, duration, fps, outputHz);
            IAudioStream current = sourceStream;
            foreach (var audioEffect in cameraEffects.Concat(placementEffects).Where(candidate => candidate.IsEnabled))
            {
#if NET11_0_OR_GREATER
                var processor = audioEffect.CreateAudioEffect(duration, fps);
#else
                var processor = audioEffect.CreateAudioEffect(duration);
#endif
                if (processor is null) continue;
                processor.Input = current;
                processors.Add(processor);
                current = processor;
            }
            Stream = current;
        }

        public bool Matches(MultiScreenPlacementEntry placement, CameraSourceEntry camera) =>
            filePath.Equals(camera.FilePath, StringComparison.OrdinalIgnoreCase) &&
            trackIndex == camera.AudioTrackIndex &&
            ReferenceEquals(cameraEffects, camera.AudioEffects) &&
            ReferenceEquals(placementEffects, placement.AudioEffects);

        public void Dispose()
        {
            for (var i = processors.Count - 1; i >= 0; i--) processors[i].Dispose();
            processors.Clear();
            Stream = null;
            sourceStream.Dispose();
            source.Dispose();
        }
    }

    private sealed class CameraAudioSourceStream : AudioStreamBase
    {
        private readonly IAudioFileSource source;
        private readonly MultiCamAudioEffect effect;
        private readonly CameraSourceEntry entry;
        private readonly TimeSpan duration;
        private readonly int fps;
        private readonly int outputHz;
        private readonly int cacheFrames;
        private float[] sourceBuffer = [];
        private float[] outputCache = [];
        private long cacheStartPosition = -1;
        private int cacheValidSamples;

        public override int Hz => outputHz;
        public override long Duration => (long)(duration.TotalSeconds * outputHz) * 2;

        public CameraAudioSourceStream(IAudioFileSource source, MultiCamAudioEffect effect, CameraSourceEntry entry, TimeSpan duration, int fps, int outputHz)
        {
            this.source = source;
            this.effect = effect;
            this.entry = entry;
            this.duration = duration;
            this.fps = fps;
            this.outputHz = Math.Max(1, outputHz);
            cacheFrames = (effect.LinkedVideoEffect?.OriginalVideoTiming ?? effect.OriginalVideoTiming)?.CanUseLargeAudioBlocks == true
                ? 8192
                : ProcessingBlockFrames;
        }

        protected override void seek(long position) { }

        protected override int read(float[] destBuffer, int offset, int count)
        {
            Array.Clear(destBuffer, offset, count);
            if (count < 2) return count;

            var writtenSamples = 0;
            while (writtenSamples < count)
            {
                var requestedPosition = Position + writtenSamples;
                var cacheEnd = cacheStartPosition + cacheValidSamples;
                if (cacheStartPosition < 0 || requestedPosition < cacheStartPosition || requestedPosition >= cacheEnd)
                    FillOutputCache(requestedPosition);

                var cacheOffset = (int)(requestedPosition - cacheStartPosition);
                var copyCount = Math.Min(count - writtenSamples, cacheValidSamples - cacheOffset);
                if (copyCount <= 0) break;
                Array.Copy(outputCache, cacheOffset, destBuffer, offset + writtenSamples, copyCount);
                writtenSamples += copyCount;
            }
            return count;
        }

        private void FillOutputCache(long outputPosition)
        {
            var outputFrames = cacheFrames;
            var sampleCount = outputFrames * 2;
            if (outputCache.Length < sampleCount) Array.Resize(ref outputCache, sampleCount);
            Array.Clear(outputCache, 0, sampleCount);
            cacheStartPosition = outputPosition;
            cacheValidSamples = sampleCount;

            var durationFrames = Math.Max(1, (int)Math.Round(duration.TotalSeconds * fps));
            var timing = effect.LinkedVideoEffect?.OriginalVideoTiming ?? effect.OriginalVideoTiming;

            for (var blockStart = 0; blockStart < outputFrames; blockStart += cacheFrames)
            {
                var blockCount = Math.Min(cacheFrames, outputFrames - blockStart);
                var itemStart = TimeAt(outputPosition + blockStart * 2L);
                var itemEnd = TimeAt(outputPosition + (blockStart + blockCount) * 2L);
                var sourceStart = GetParentSourceTime(timing, itemStart, durationFrames) + entry.SyncOffset;
                var sourceEnd = GetParentSourceTime(timing, itemEnd, durationFrames) + entry.SyncOffset;
                var sourceDuration = source.Duration;
                var startSeconds = Math.Clamp(sourceStart.TotalSeconds, 0, sourceDuration.TotalSeconds);
                var endSeconds = Math.Clamp(sourceEnd.TotalSeconds, 0, sourceDuration.TotalSeconds);
                if (startSeconds >= sourceDuration.TotalSeconds && endSeconds >= sourceDuration.TotalSeconds) continue;

                var lowSeconds = Math.Min(startSeconds, endSeconds);
                var highSeconds = Math.Max(startSeconds, endSeconds);
                var lowFrame = (long)Math.Floor(lowSeconds * source.Hz);
                var requiredFrames = (int)Math.Clamp(Math.Ceiling((highSeconds - lowSeconds) * source.Hz) + 2, 2, 524_288);
                EnsureBufferCapacity(requiredFrames * 2);
                source.Seek(TimeSpan.FromSeconds(lowSeconds));
                var read = source.Read(sourceBuffer, 0, requiredFrames * 2);
                if (read <= 0) continue;
                var readFrames = read / 2;

                for (var blockFrame = 0; blockFrame < blockCount; blockFrame++)
                {
                    var blockProgress = blockFrame / (double)blockCount;
                    var sourceSeconds = startSeconds + (endSeconds - startSeconds) * blockProgress;
                    var sourceFrame = sourceSeconds * source.Hz - lowFrame;
                    var lower = (int)Math.Floor(sourceFrame);
                    if (lower < 0 || lower >= readFrames) continue;
                    var upper = Math.Min(lower + 1, readFrames - 1);
                    var fraction = (float)(sourceFrame - lower);
                    var sampleIndex = (blockStart + blockFrame) * 2;
                    for (var channel = 0; channel < 2; channel++)
                    {
                        var a = sourceBuffer[lower * 2 + channel];
                        var b = sourceBuffer[upper * 2 + channel];
                        outputCache[sampleIndex + channel] = a + (b - a) * fraction;
                    }
                }
            }

        }

        private TimeSpan TimeAt(long position) => TimeSpan.FromSeconds(position / (2d * outputHz));

        private TimeSpan GetParentSourceTime(VideoItemTiming? timing, TimeSpan position, int durationFrames) =>
            timing?.GetSourceTime(position, durationFrames, fps) ?? position;

        private void EnsureBufferCapacity(int required)
        {
            if (sourceBuffer.Length < required)
                Array.Resize(ref sourceBuffer, Math.Min(required, 1_048_576));
        }

        protected override void Dispose(bool disposing)
        {
            sourceBuffer = [];
            outputCache = [];
            base.Dispose(disposing);
        }
    }
}
