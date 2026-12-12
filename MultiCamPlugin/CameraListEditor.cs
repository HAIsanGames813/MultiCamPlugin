using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiCamPlugin;

public sealed class CameraListEditor : UserControl, IPropertyEditorControl2
{
    private readonly ListBox cameraList = new() { MinHeight = 72, MaxHeight = 180, BorderThickness = new Thickness(0) };
    private readonly Button removeButton = MakeToolButton("−", "選択したカメラを削除");
    private readonly Button moveUpButton = MakeToolButton("▲", "上のカメラと入れ替え");
    private readonly Button moveDownButton = MakeToolButton("▼", "下のカメラと入れ替え");
    private readonly Button syncButton = new() { Content = "波形で自動同期", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(7, 3, 7, 3) };

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;
    private ItemProperty[]? itemProperties;
    public ItemProperty[]? ItemProperties
    {
        get => itemProperties;
        set
        {
            itemProperties = value;
            foreach (var property in value ?? [])
            {
                if (property.Item is not VideoItem sourceItem) continue;
                if (property.PropertyOwner is MultiCamEffect videoEffect) videoEffect.SetOriginalVideoItem(sourceItem);
                if (property.PropertyOwner is MultiCamAudioEffect audioEffect) audioEffect.SetOriginalVideoItem(sourceItem);
            }
        }
    }

    public ImmutableList<CameraSourceEntry> Cameras
    {
        get => (ImmutableList<CameraSourceEntry>)GetValue(CamerasProperty);
        set => SetValue(CamerasProperty, value);
    }

    public static readonly DependencyProperty CamerasProperty = DependencyProperty.Register(
        nameof(Cameras), typeof(ImmutableList<CameraSourceEntry>), typeof(CameraListEditor),
        new PropertyMetadata(ImmutableList<CameraSourceEntry>.Empty, (d, _) => ((CameraListEditor)d).RenderRows()));

    public CameraListEditor()
    {
        var root = new DockPanel();
        var toolBar = new StackPanel { Orientation = Orientation.Vertical, Width = 28 };
        var add = MakeToolButton("+", "動画を追加");
        add.Click += Add_Click;
        removeButton.Click += Remove_Click;
        moveUpButton.Click += (_, _) => MoveSelected(-1);
        moveDownButton.Click += (_, _) => MoveSelected(1);
        syncButton.Click += Sync_Click;
        toolBar.Children.Add(add);
        toolBar.Children.Add(removeButton);
        toolBar.Children.Add(moveUpButton);
        toolBar.Children.Add(moveDownButton);
        DockPanel.SetDock(toolBar, Dock.Right);
        root.Children.Add(toolBar);
        cameraList.SelectionChanged += (_, _) => { UpdateButtons(); SelectEditingCamera(); };
        cameraList.ItemTemplate = CreateCameraTemplate();
        root.Children.Add(cameraList);
        var body = new DockPanel();
        DockPanel.SetDock(syncButton, Dock.Bottom);
        body.Children.Add(syncButton);
        body.Children.Add(root);
        Content = body;
        UpdateButtons();
    }

    public void SetEditorInfo(IEditorInfo? info)
    {
        if (info is null) return;
        var runtimeInfoType = info.GetType();
        var scene = runtimeInfoType.GetProperty("Scene")?.GetValue(info) as Scene;
        if (scene is null) return;

        var videoItems = scene.Timeline.Items.OfType<VideoItem>().ToArray();
        foreach (var videoItem in videoItems)
        {
            var videoEffect = videoItem.VideoEffects.OfType<MultiCamEffect>().FirstOrDefault();
            if (videoEffect is null) continue;
            videoEffect.SetOriginalVideoItem(videoItem);
            if (videoItem.GetType().GetProperty("AudioEffects")?.GetValue(videoItem) is System.Collections.IEnumerable audioEffects)
                foreach (var audioEffect in audioEffects.Cast<object>().OfType<MultiCamAudioEffect>())
                    audioEffect.SetOriginalVideoItem(videoItem);
        }

        // Some projects detach a video's soundtrack into an AudioItem. Associate that
        // item's selector with the matching mult-camera VideoItem as well.
        var audioItems = scene.Timeline.Items.OfType<AudioItem>().ToArray();
        foreach (var audioItem in audioItems)
        {
            if (audioItem.GetType().GetProperty("AudioEffects")?.GetValue(audioItem) is not System.Collections.IEnumerable effects)
                continue;
            var audioEffects = effects.Cast<object>().OfType<MultiCamAudioEffect>().ToArray();
            if (audioEffects.Length == 0) continue;
            var matchingVideo = videoItems
                .Where(video => video.VideoEffects.OfType<MultiCamEffect>().Any())
                .OrderByDescending(video => string.Equals(video.FilePath, audioItem.FilePath, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(video => Math.Max(0, Math.Min(video.Frame + video.Length, audioItem.Frame + audioItem.Length) - Math.Max(video.Frame, audioItem.Frame)))
                .FirstOrDefault();
            if (matchingVideo is null) continue;
            foreach (var audioEffect in audioEffects)
                audioEffect.SetOriginalVideoItem(matchingVideo);
        }

        foreach (var videoItem in videoItems)
        {
            var videoEffect = videoItem.VideoEffects.OfType<MultiCamEffect>().FirstOrDefault();
            if (videoEffect is null) continue;
            var previousItem = videoItems.Where(candidate =>
                    !ReferenceEquals(candidate, videoItem) &&
                    candidate.Layer == videoItem.Layer &&
                    candidate.Frame + candidate.Length == videoItem.Frame &&
                    !candidate.IsHidden)
                .OrderByDescending(candidate => candidate.Frame)
                .FirstOrDefault();
            var previousEffect = previousItem?.VideoEffects.OfType<MultiCamEffect>().FirstOrDefault();
            if (previousItem is null || previousEffect is null)
            {
                videoEffect.SetIncomingCut(-1, -1);
                continue;
            }

            var previousNumber = (int)Math.Round(
                previousEffect.ActiveCamera.GetValue(Math.Max(0, previousItem.Length - 1), Math.Max(1, previousItem.Length), scene.FPS),
                MidpointRounding.AwayFromZero);
            var currentNumber = (int)Math.Round(
                videoEffect.ActiveCamera.GetValue(0, Math.Max(1, videoItem.Length), scene.FPS),
                MidpointRounding.AwayFromZero);
            var before = ResolveCameraIndex(previousEffect, videoEffect, previousNumber);
            var after = ResolveCameraIndex(videoEffect, videoEffect, currentNumber);
            videoEffect.SetIncomingCut(before, after);
        }
    }

    private static int ResolveCameraIndex(MultiCamEffect source, MultiCamEffect target, int cameraNumber)
    {
        if (cameraNumber == 1) return 0;
        var sourceIndex = cameraNumber - 2;
        if (sourceIndex < 0 || sourceIndex >= source.Cameras.Count) return -1;
        var path = source.Cameras[sourceIndex].FilePath;
        var targetIndex = target.Cameras.FindIndex(camera => camera.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
        return targetIndex < 0 ? -1 : targetIndex + 1;
    }

    private void RenderRows()
    {
        if (cameraList is null) return;
        var selectedIndex = cameraList.SelectedIndex;
        var selectedCamera = cameraList.SelectedItem as CameraSourceEntry;
        var selectedId = selectedCamera?.SelectionId;
        for (var i = 0; i < Cameras.Count; i++) Cameras[i].SetCameraNumber(i + 2);
        cameraList.ItemsSource = Cameras;
        var restoredIndex = selectedId is null ? -1 : Cameras.FindIndex(camera => camera.SelectionId == selectedId.Value);
        if (restoredIndex < 0 && selectedCamera is not null) restoredIndex = Cameras.IndexOf(selectedCamera);
        if (restoredIndex < 0 && Cameras.Count > 0) restoredIndex = Math.Clamp(selectedIndex, 0, Cameras.Count - 1);
        if (restoredIndex >= 0) cameraList.SelectedIndex = restoredIndex;
        else cameraList.SelectedIndex = -1;
        if (restoredIndex >= 0) SelectEditingCamera();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (removeButton is null) return;
        removeButton.IsEnabled = cameraList.SelectedItem is CameraSourceEntry;
        moveUpButton.IsEnabled = cameraList.SelectedIndex > 0;
        moveDownButton.IsEnabled = cameraList.SelectedIndex >= 0 && cameraList.SelectedIndex < Cameras.Count - 1;
        syncButton.IsEnabled = cameraList.SelectedIndex >= 0 && Cameras.Count > 0;
    }

    private void SelectEditingCamera()
    {
        var index = cameraList.SelectedIndex;
        if (index < 0) return;
        foreach (var property in ItemProperties ?? [])
        {
            if (property.PropertyOwner is MultiCamEffect videoEffect)
                videoEffect.SelectCamera(index);
        }
    }

    private void MoveSelected(int direction)
    {
        var from = cameraList.SelectedIndex;
        var to = from + direction;
        if (from < 0 || to < 0 || to >= Cameras.Count) return;
        EditAll(list =>
        {
            var item = list[from];
            return list.RemoveAt(from).Insert(to, item);
        });
        cameraList.SelectedIndex = to;
    }

    private static Button MakeToolButton(string glyph, string tooltip) => new()
    {
        Content = glyph,
        ToolTip = tooltip,
        Height = 27,
        Padding = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center
    };

    private static DataTemplate CreateCameraTemplate()
    {
        var converter = new FileThumbnailConverter();
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

        var number = new FrameworkElementFactory(typeof(TextBlock));
        number.SetValue(FrameworkElement.WidthProperty, 42d);
        number.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        number.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Right);
        number.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 1, 4, 1));
        number.SetBinding(TextBlock.TextProperty, new Binding(nameof(CameraSourceEntry.CameraNumber))
        {
            Converter = CameraNumberConverter.Instance
        });
        row.AppendChild(number);

        var image = new FrameworkElementFactory(typeof(Image));
        image.SetValue(FrameworkElement.WidthProperty, 48d);
        image.SetValue(FrameworkElement.HeightProperty, 27d);
        image.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 1, 7, 1));
        image.SetValue(Image.StretchProperty, Stretch.UniformToFill);
        image.SetBinding(Image.SourceProperty, new Binding(nameof(CameraSourceEntry.FilePath)) { Converter = converter });
        row.AppendChild(image);

        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(CameraSourceEntry.DisplayName)));
        row.AppendChild(name);

        return new DataTemplate(typeof(CameraSourceEntry)) { VisualTree = row };
    }

    private void UpdateCamera(int index, Action<CameraSourceEntry> update)
    {
        if (index < 0 || index >= Cameras.Count) return;
        EditAll(list =>
        {
            update(list[index]);
            return list.SetItem(index, list[index]);
        });
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "カメラ映像を登録",
            Filter = "動画ファイル|*.mp4;*.mov;*.mkv;*.avi;*.wmv;*.m4v;*.webm|すべてのファイル|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog() != true) return;
        EditAll(list =>
        {
            var updated = list;
            foreach (var path in dialog.FileNames)
            {
                if (updated.Any(camera => camera.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                updated = updated.Add(new CameraSourceEntry { FilePath = path });
            }
            return updated;
        });
        cameraList.SelectedIndex = Math.Max(0, Cameras.Count - 1);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var index = cameraList.SelectedIndex;
        if (index < 0) return;
        EditAll(list => list.RemoveAt(index));
        if (Cameras.Count > 0) cameraList.SelectedIndex = Math.Min(index, Cameras.Count - 1);
    }

    private async void Sync_Click(object sender, RoutedEventArgs e)
    {
        var targetIndex = cameraList.SelectedIndex;
        if (targetIndex < 0 || targetIndex >= Cameras.Count) return;
        syncButton.IsEnabled = false;
        try
        {
            var referencePath = GetOriginalVideoPath() ?? Cameras[0].FilePath;
            var targetPath = Cameras[targetIndex].FilePath;
            var offset = await Task.Run(() => AudioSyncAnalyzer.FindOffset(referencePath, targetPath));
            UpdateCamera(targetIndex, entry => entry.SyncOffset = TimeSpan.FromSeconds(offset));
            syncButton.Content = $"同期しました ({offset:+0.000;-0.000;0.000} 秒)";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"波形を解析できませんでした。開始位置を手動で調整してください。\n{ex.Message}", "マルチカム", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            UpdateButtons();
        }
    }

    private void EditAll(Func<ImmutableList<CameraSourceEntry>, ImmutableList<CameraSourceEntry>> edit)
    {
        if (ItemProperties is null) return;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        foreach (var property in ItemProperties)
        {
            var current = property.GetValue<ImmutableList<CameraSourceEntry>>() ?? ImmutableList<CameraSourceEntry>.Empty;
            property.SetValue(edit(current));
        }
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private string? GetOriginalVideoPath() => ItemProperties?
        .Select(property => property.PropertyOwner switch
        {
            MultiCamEffect effect => effect.OriginalVideoTiming?.OriginalFilePath,
            _ => null
        })
        .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
}

internal sealed class CameraNumberConverter : IValueConverter
{
    public static CameraNumberConverter Instance { get; } = new();
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is int cameraNumber ? $"{cameraNumber}カメ" : string.Empty;
    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
}

internal sealed class FileThumbnailConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (value is not string path) return null;
        var bitmap = YukkuriMovieMaker.Commons.ShellThumbnail.GetThumbnailFromFactory(path, 96, 54)
            ?? YukkuriMovieMaker.Commons.ShellThumbnail.GetThumbnail(path, 96, 54);
        if (bitmap?.CanFreeze == true) bitmap.Freeze();
        return bitmap;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
}

internal static class AudioSyncAnalyzer
{
    private const int EnvelopeHz = 50;
    private const int AnalysisSeconds = 90;
    private const int MaxOffsetSeconds = 30;

    public static double FindOffset(string referencePath, string targetPath)
    {
        var reference = ReadEnvelope(referencePath);
        var target = ReadEnvelope(targetPath);
        if (reference.Length < EnvelopeHz * 3 || target.Length < EnvelopeHz * 3)
            throw new InvalidOperationException("同期に使える音声が短すぎます。");

        var maxLag = MaxOffsetSeconds * EnvelopeHz;
        var bestScore = double.NegativeInfinity;
        var bestLag = 0;
        for (var lag = -maxLag; lag <= maxLag; lag += 2)
        {
            var startReference = Math.Max(0, -lag);
            var startTarget = Math.Max(0, lag);
            var count = Math.Min(reference.Length - startReference, target.Length - startTarget);
            count = Math.Min(count, AnalysisSeconds * EnvelopeHz);
            if (count < EnvelopeHz * 3) continue;

            double sumA = 0, sumB = 0;
            for (var i = 0; i < count; i++) { sumA += reference[startReference + i]; sumB += target[startTarget + i]; }
            var meanA = sumA / count;
            var meanB = sumB / count;
            double covariance = 0, energyA = 0, energyB = 0;
            for (var i = 0; i < count; i++)
            {
                var a = reference[startReference + i] - meanA;
                var b = target[startTarget + i] - meanB;
                covariance += a * b;
                energyA += a * a;
                energyB += b * b;
            }
            var score = covariance / Math.Sqrt(Math.Max(1e-18, energyA * energyB));
            if (score > bestScore) { bestScore = score; bestLag = lag; }
        }

        if (bestScore < 0.08) throw new InvalidOperationException("共通する音声の特徴を見つけられませんでした。");
        return (double)bestLag / EnvelopeHz;
    }

    private static float[] ReadEnvelope(string filePath)
    {
        using var source = AudioFileSourceFactory.Create(filePath, 0)
            ?? throw new InvalidOperationException($"音声を読み込めません: {System.IO.Path.GetFileName(filePath)}");
        source.Seek(TimeSpan.Zero);
        var bucketFrames = Math.Max(1, source.Hz / EnvelopeHz);
        var buffer = new float[bucketFrames * 2];
        var result = new List<float>(AnalysisSeconds * EnvelopeHz);
        for (var bucket = 0; bucket < AnalysisSeconds * EnvelopeHz; bucket++)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            double energy = 0;
            for (var i = 0; i < read; i++) energy += buffer[i] * buffer[i];
            result.Add((float)Math.Sqrt(energy / read));
            if (read < buffer.Length) break;
        }
        return result.ToArray();
    }
}
