using System.Windows;
using System.Windows.Controls;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Plugin.Transition;
using YukkuriMovieMaker.Transition;

namespace MultiCamPlugin;

[AttributeUsage(AttributeTargets.Property)]
public sealed class TransitionPluginSelectorAttribute : PropertyEditorAttribute2
{
    public override FrameworkElement Create() => new TransitionPluginSelector();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is not TransitionPluginSelector selector) throw new ArgumentException("Unexpected control type.", nameof(control));
        selector.ItemProperties = itemProperties;
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is TransitionPluginSelector selector) selector.ItemProperties = null;
    }
}

public sealed class TransitionPluginSelector : UserControl, IPropertyEditorControl2
{
    private sealed record Choice(Type Type, string Name);
    private readonly ComboBox comboBox = new() { MinWidth = 180, DisplayMemberPath = nameof(Choice.Name), SelectedValuePath = nameof(Choice.Type) };
    private ItemProperty[]? itemProperties;
    private bool isUpdating;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public ItemProperty[]? ItemProperties
    {
        get => itemProperties;
        set
        {
            itemProperties = value;
            isUpdating = true;
            try
            {
                comboBox.ItemsSource = value is null
                    ? null
                    : TransitionFactory.OrderdPlugins
                        .Where(plugin => plugin.GetType().GetCustomAttributes(typeof(ObsoleteAttribute), false).Length == 0)
                        .Select(plugin => new Choice(plugin.GetType(), plugin.Name))
                        .ToArray();
                comboBox.SelectedValue = value?.FirstOrDefault()?.GetValue<Type>();
            }
            finally { isUpdating = false; }
        }
    }

    public TransitionPluginSelector()
    {
        CustomControlWheelRouting.Attach(this);
        comboBox.SelectionChanged += OnSelectionChanged;
        Content = comboBox;
    }

    public void SetEditorInfo(IEditorInfo? info) { }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (isUpdating || comboBox.SelectedValue is not Type type || ItemProperties is null) return;
        BeginEdit?.Invoke(this, EventArgs.Empty);
        foreach (var itemProperty in ItemProperties) itemProperty.SetValue(type);
        EndEdit?.Invoke(this, EventArgs.Empty);
    }
}
