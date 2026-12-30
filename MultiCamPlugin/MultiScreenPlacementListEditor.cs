using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace MultiCamPlugin;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class MultiScreenPlacementListEditorAttribute : PropertyEditorAttribute2
{
    public MultiScreenPlacementListEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;
    public override FrameworkElement Create() => new MultiScreenPlacementListEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is MultiScreenPlacementListEditor editor) editor.ItemProperties = itemProperties;
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is MultiScreenPlacementListEditor editor) editor.ItemProperties = null;
    }
}

internal sealed class MultiScreenPlacementListEditor : UserControl, IPropertyEditorControl2
{
    private sealed record PlacementRow(MultiScreenPlacementEntry Entry, int CameraNumber, string FilePath, string DisplayName);

    private readonly ListBox list = new() { MinHeight = 54, MaxHeight = 150, BorderThickness = new Thickness(0), SelectionMode = SelectionMode.Extended };
    private readonly Button addButton = MakeIconButton("M6,1 L6,11 M1,6 L11,6", "配置を追加");
    private readonly Button removeButton = MakeIconButton("M1,6 L11,6", "選択した配置を削除");
    private readonly Button duplicateButton = MakeIconButton("M4,1 L11,1 L11,8 L4,8 Z M1,4 L8,4 L8,11 L1,11 Z", "選択した配置を複製");
    private readonly Button moveUpButton = MakeIconButton("M1,8 L6,3 L11,8", "上へ移動");
    private readonly Button moveDownButton = MakeIconButton("M1,4 L6,9 L11,4", "下へ移動");
    private ItemProperty[]? itemProperties;
    private bool updatingSelection;
    private bool updatingRows;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;
    public ItemProperty[]? ItemProperties
    {
        get => itemProperties;
        set
        {
            itemProperties = value;
            if (value is not null) RenderRows();
        }
    }

    public MultiScreenPlacementListEditor()
    {
        CustomControlWheelRouting.Attach(this);
        var toolbar = new StackPanel { Orientation = Orientation.Vertical, Width = 28 };
        addButton.Click += Add_Click;
        removeButton.Click += Remove_Click;
        duplicateButton.Click += Duplicate_Click;
        moveUpButton.Click += (_, _) => MoveSelected(-1);
        moveDownButton.Click += (_, _) => MoveSelected(1);
        toolbar.Children.Add(addButton);
        toolbar.Children.Add(removeButton);
        toolbar.Children.Add(duplicateButton);
        toolbar.Children.Add(moveUpButton);
        toolbar.Children.Add(moveDownButton);
        DockPanel.SetDock(toolbar, Dock.Right);

        var root = new DockPanel();
        root.Children.Add(toolbar);
        list.ItemTemplate = CreateTemplate();
        list.SelectionChanged += (_, _) =>
        {
            if (!updatingSelection) SelectPlacements(SelectedIndices());
            UpdateButtons();
        };
        list.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(PlacementVisibilityChanged));
        list.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(PlacementNoteChanged));
        root.Children.Add(list);
        Content = root;
        UpdateButtons();
    }

    public void SetEditorInfo(IEditorInfo? info) { }

    private MultiCamEffect? SelectedEffect => itemProperties?.Select(property => property.PropertyOwner)
        .OfType<MultiCamEffect>().FirstOrDefault();

    private void RenderRows()
    {
        if (list is null) return;
        var effect = SelectedEffect;
        if (effect is null) return;
        var selectedIndices = effect.SelectedPlacementIndices.ToArray();
        var rows = effect?.MultiScreenPlacements.Select(placement =>
        {
            var cameraIndex = effect.ResolveCameraIndex(placement.CameraId);
            var path = effect.GetCameraPath(placement.CameraId);
            return new PlacementRow(placement, Math.Max(1, cameraIndex + 1), path, System.IO.Path.GetFileName(path));
        }).ToArray() ?? [];

        updatingRows = true;
        updatingSelection = true;
        try
        {
            list.ItemsSource = rows;
            list.SelectedItems.Clear();
            foreach (var index in selectedIndices.Where(index => index < rows.Length)) list.SelectedItems.Add(rows[index]);
        }
        finally
        {
            updatingSelection = false;
            updatingRows = false;
        }
        UpdateButtons();
    }

    private void SelectPlacements(IEnumerable<int> indices)
    {
        var selectedIndices = indices.ToArray();
        foreach (var property in itemProperties ?? [])
            if (property.PropertyOwner is MultiCamEffect effect) effect.SelectPlacements(selectedIndices);
    }

    private int[] SelectedIndices() => list.SelectedItems.Cast<object>().OfType<PlacementRow>()
        .Select(row => list.Items.IndexOf(row)).Where(index => index >= 0).OrderBy(index => index).ToArray();

    private void PlacementVisibilityChanged(object sender, RoutedEventArgs e)
    {
        if (updatingRows) return;
        if (e.OriginalSource is not CheckBox checkBox || checkBox.DataContext is not PlacementRow row || checkBox.IsChecked is not bool isVisible)
            return;
        var rowIndex = list.Items.IndexOf(row);
        if (rowIndex < 0) return;
        var selected = SelectedIndices();
        var targetIndices = selected.Contains(rowIndex) && selected.Length > 1 ? selected : [rowIndex];
        EditAll(placements =>
        {
            var result = placements;
            foreach (var index in targetIndices)
                if (index >= 0 && index < result.Count)
                {
                    result[index].IsVisible = isVisible;
                    result = result.SetItem(index, result[index]);
                }
            return result;
        });
    }

    private void PlacementNoteChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingRows) return;
        if (e.OriginalSource is not TextBox textBox || !textBox.IsKeyboardFocusWithin || textBox.DataContext is not PlacementRow row) return;
        var rowIndex = list.Items.IndexOf(row);
        if (rowIndex < 0) return;
        var selected = SelectedIndices();
        var targetIndices = selected.Contains(rowIndex) && selected.Length > 1 ? selected : [rowIndex];
        BeginEdit?.Invoke(this, EventArgs.Empty);
        foreach (var property in itemProperties ?? [])
        {
            var placements = property.GetValue<ImmutableList<MultiScreenPlacementEntry>>() ?? [];
            var updated = placements;
            foreach (var index in targetIndices)
            {
                if (index < 0 || index >= placements.Count) continue;
                var placement = placements[index];
                placement.Note = textBox.Text;
                updated = updated.SetItem(index, placement);
            }
            property.SetValue(updated);
        }
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var effect = SelectedEffect;
        if (effect is null) return;
        effect.OriginalCameraSettings.IsOriginal = true;
        effect.OriginalCameraSettings.SetCameraNumber(1);
        for (var i = 0; i < effect.Cameras.Count; i++) effect.Cameras[i].SetCameraNumber(i + 2);
        var menu = new ContextMenu();
        var cameraEntries = new[] { effect.OriginalCameraSettings }.Concat(effect.Cameras).ToArray();
        for (var cameraIndex = 0; cameraIndex < cameraEntries.Length; cameraIndex++)
        {
            var camera = cameraEntries[cameraIndex];
            var localCameraIndex = cameraIndex;
            var path = camera.IsOriginal ? effect.GetCameraPath(camera.SelectionId) : camera.FilePath;
            var menuItem = new MenuItem
            {
                Header = $"{camera.CameraNumber}カメ　{System.IO.Path.GetFileName(path)}",
                Icon = new Image { Source = new FileThumbnailConverter().Convert(path, typeof(ImageSource), null!, System.Globalization.CultureInfo.CurrentCulture) as ImageSource, Width = 32, Height = 18, Stretch = Stretch.UniformToFill }
            };
            menuItem.Click += (_, _) => AddPlacement(localCameraIndex);
            menu.Items.Add(menuItem);
        }
        addButton.ContextMenu = menu;
        menu.PlacementTarget = addButton;
        // Open after the button's mouse/click processing has finished. Opening
        // synchronously in Click lets WPF treat the release as an outside click
        // and immediately dismiss the context menu.
        addButton.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (addButton.IsLoaded && ReferenceEquals(addButton.ContextMenu, menu))
                menu.IsOpen = true;
        }));
    }

    private void AddPlacement(int cameraIndex)
    {
        if (itemProperties is null) return;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        foreach (var property in itemProperties)
        {
            if (property.PropertyOwner is not MultiCamEffect targetEffect) continue;
            var camera = targetEffect.GetCameraSettings(cameraIndex);
            if (camera is null) continue;
            var placements = property.GetValue<ImmutableList<MultiScreenPlacementEntry>>() ?? [];
            property.SetValue(placements.Add(new MultiScreenPlacementEntry { CameraId = camera.SelectionId }));
        }
        EndEdit?.Invoke(this, EventArgs.Empty);
        RenderRows();
        if (SelectedEffect is { } selectedEffect) list.SelectedIndex = selectedEffect.MultiScreenPlacements.Count - 1;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var indices = SelectedIndices().OrderByDescending(index => index).ToArray();
        if (indices.Length == 0) return;
        EditAll(items => indices.Where(index => index >= 0 && index < items.Count).Aggregate(items, (current, index) => current.RemoveAt(index)));
        if (SelectedEffect is { } effect && effect.MultiScreenPlacements.Count > 0)
            list.SelectedIndex = Math.Min(indices.Min(), effect.MultiScreenPlacements.Count - 1);
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        var indices = SelectedIndices();
        if (indices.Length == 0) return;
        EditAll(items =>
        {
            var result = items;
            foreach (var index in indices.OrderByDescending(index => index))
                if (index >= 0 && index < result.Count) result = result.Insert(index + 1, result[index].Duplicate());
            return result;
        });
        list.SelectedItems.Clear();
        foreach (var index in indices.Select((value, i) => value + i + 1).Where(index => index < list.Items.Count))
            list.SelectedItems.Add(list.Items[index]);
    }

    private void MoveSelected(int direction)
    {
        var selected = SelectedIndices();
        var count = SelectedEffect?.MultiScreenPlacements.Count ?? 0;
        if (selected.Length == 0) return;
        EditAll(items =>
        {
            var result = items;
            var indices = direction < 0 ? selected.OrderBy(index => index) : selected.OrderByDescending(index => index);
            foreach (var from in indices)
            {
                var to = from + direction;
                if (from < 0 || from >= result.Count || to < 0 || to >= result.Count) continue;
                var item = result[from];
                result = result.RemoveAt(from).Insert(to, item);
            }
            return result;
        });
        list.SelectedItems.Clear();
        foreach (var index in selected.Select(index => index + direction).Where(index => index >= 0 && index < list.Items.Count))
            list.SelectedItems.Add(list.Items[index]);
    }

    private void EditAll(Func<ImmutableList<MultiScreenPlacementEntry>, ImmutableList<MultiScreenPlacementEntry>> edit)
    {
        if (itemProperties is null) return;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        foreach (var property in itemProperties)
        {
            var items = property.GetValue<ImmutableList<MultiScreenPlacementEntry>>() ?? ImmutableList<MultiScreenPlacementEntry>.Empty;
            property.SetValue(edit(items));
        }
        EndEdit?.Invoke(this, EventArgs.Empty);
        RenderRows();
    }

    private void UpdateButtons()
    {
        var indices = list is null ? [] : SelectedIndices();
        var count = SelectedEffect?.MultiScreenPlacements.Count ?? 0;
        removeButton.IsEnabled = indices.Length > 0;
        duplicateButton.IsEnabled = indices.Length > 0;
        moveUpButton.IsEnabled = indices.Any(index => index > 0);
        moveDownButton.IsEnabled = indices.Any(index => index >= 0 && index < count - 1);
    }

    private static Button MakeIconButton(string geometry, string tooltip)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            StrokeThickness = 1.5,
            Fill = Brushes.Transparent,
            Stretch = Stretch.Uniform,
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });
        return new Button
        {
            Content = path,
            ToolTip = tooltip,
            Width = 26,
            Height = 25,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
    }

    private static DataTemplate CreateTemplate()
    {
        var root = new FrameworkElementFactory(typeof(StackPanel));
        root.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var visible = new FrameworkElementFactory(typeof(CheckBox));
        visible.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        visible.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 3, 0));
        visible.SetBinding(CheckBox.IsCheckedProperty, new Binding("Entry.IsVisible") { Mode = BindingMode.OneWay });
        root.AppendChild(visible);
        var number = new FrameworkElementFactory(typeof(TextBlock));
        number.SetValue(FrameworkElement.WidthProperty, 44d);
        number.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        number.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Right);
        number.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 1, 4, 1));
        number.SetBinding(TextBlock.TextProperty, new Binding(nameof(PlacementRow.CameraNumber)) { StringFormat = "{0}カメ" });
        root.AppendChild(number);
        var thumbnail = new FrameworkElementFactory(typeof(Image));
        thumbnail.SetValue(FrameworkElement.WidthProperty, 48d);
        thumbnail.SetValue(FrameworkElement.HeightProperty, 27d);
        thumbnail.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 1, 7, 1));
        thumbnail.SetValue(Image.StretchProperty, Stretch.UniformToFill);
        thumbnail.SetBinding(Image.SourceProperty, new Binding(nameof(PlacementRow.FilePath)) { Converter = new FileThumbnailConverter() });
        root.AppendChild(thumbnail);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(PlacementRow.DisplayName)));
        root.AppendChild(name);
        var separator = new FrameworkElementFactory(typeof(TextBlock));
        separator.SetValue(TextBlock.TextProperty, " / ");
        separator.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        root.AppendChild(separator);
        var note = new FrameworkElementFactory(typeof(TextBox));
        note.SetValue(FrameworkElement.WidthProperty, 180d);
        note.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        note.SetBinding(TextBox.TextProperty, new Binding("Entry.Note") { Mode = BindingMode.OneWay });
        root.AppendChild(note);
        return new DataTemplate(typeof(PlacementRow)) { VisualTree = root };
    }
}
