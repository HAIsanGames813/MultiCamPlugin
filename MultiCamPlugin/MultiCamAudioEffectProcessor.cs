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
    }

    protected override int read(float[] destBuffer, int offset, int count)
    {
        Array.Clear(destBuffer, offset, count);
        if (count < 2) return count;

        var cameras = effect.LinkedVideoEffect?.Cameras ?? effect.Cameras;
        var volumeCameras = effect.RuntimeVolumeCameras;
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
                if (originalInputNeedsSeek)
                {
                    Input?.Seek(outputPosition);
                    originalInputNeedsSeek = false;
                }
                var read = Input?.Read(destBuffer, offset + written, blockCount) ?? 0;
                if (read < blockCount) Array.Clear(destBuffer, offset + written + Math.Max(0, read), blockCount - Math.Max(0, read));
                written += blockCount;
                continue;
            }

            originalInputNeedsSeek = true;
            var cameraIndex = cameraNumber - 2;
            if (cameraIndex < 0 || cameraIndex >= cameras.Count || cameraIndex >= volumeCameras.Count)
            {
                ReleaseActiveSource();
                written += blockCount;
                continue;
            }

            var entry = cameras[cameraIndex];
            var cameraVolume = volumeCameras[cameraIndex].Volume;
            var volume = (float)Math.Clamp(cameraVolume.GetValue(
                outputPosition / 2,
                Math.Max(1L, (long)(duration.TotalSeconds * Hz)),
                Hz) / 100d, 0d, 100d);
            if (volume <= 0f)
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

            written += blockCount;
        }

        return count;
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
        var cameraVolumeProcessor = new CameraVolumeAudioEffectProcessor(entry, duration);
        cameraVolumeProcessor.Input = stream;
        activeAudioEffects.Add(cameraVolumeProcessor);
        stream = cameraVolumeProcessor;
        activeAudioStream = stream;
        activeAudioStream.Seek(outputPosition);
    }

    private void ReleaseActiveSource()
    {
        for (var index = activeAudioEffects.Count - 1; index >= 0; index--)
            activeAudioEffects[index].Dispose();
        activeAudioEffects.Clear();
        activeAudioStream = null;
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
        if (disposing) ReleaseActiveSource();
        base.Dispose(disposing);
    }

    /// <summary>Uses the same sample-clock evaluation as YMM4's built-in VolumeEffect.</summary>
    private sealed class CameraVolumeAudioEffectProcessor(CameraSourceEntry camera, TimeSpan duration) : AudioEffectProcessorBase
    {
        public override int Hz => Input?.Hz ?? 48000;
        public override long Duration => Input?.Duration ?? 0;

        protected override void seek(long position) => Input?.Seek(position);

        protected override int read(float[] destBuffer, int offset, int count)
        {
            if (Input is not { } input) return 0;
            var startPosition = Position;
            var read = input.Read(destBuffer, offset, count);
            var totalFrames = Math.Max(1L, (long)(input.Hz * duration.TotalSeconds));
            var volume = camera.Volume;
            for (var i = 0; i < read; i++)
            {
                var sampleFrame = (startPosition + i) / 2;
                destBuffer[offset + i] *= (float)(volume.GetValue(sampleFrame, totalFrames, input.Hz) / 100d);
            }
            return read;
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
