using System.Windows;
using System.Windows.Controls;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using MultiCamPlugin.EmbeddedScreenSplit;

namespace MultiCamPlugin;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class EmbeddedScreenSplitSettingsEditorAttribute : PropertyEditorAttribute2
{
    public EmbeddedScreenSplitSettingsEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;

    public override FrameworkElement Create() => new EmbeddedScreenSplitSettingsEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is EmbeddedScreenSplitSettingsEditor editor && itemProperties.FirstOrDefault()?.GetValue<ExtendedScreenSplitEffect>() is { } settings)
            editor.Settings = settings;
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is EmbeddedScreenSplitSettingsEditor editor) editor.Settings = null;
    }
}

internal sealed class EmbeddedScreenSplitSettingsEditor : UserControl, IPropertyEditorControl2
{
    private readonly PropertiesEditor propertiesEditor = new() { IsScrollViewerEnabled = false };
    private ItemProperty[]? itemProperties;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public ItemProperty[]? ItemProperties
    {
        get => itemProperties;
        set => itemProperties = value;
    }

    public void SetEditorInfo(IEditorInfo? info) { }

    public ExtendedScreenSplitEffect? Settings
    {
        get => propertiesEditor.Target as ExtendedScreenSplitEffect;
        set
        {
            propertiesEditor.Target = value;
            propertiesEditor.ParentGroup = string.Empty;
        }
    }

    public EmbeddedScreenSplitSettingsEditor()
    {
        CustomControlWheelRouting.Attach(this);
        propertiesEditor.BeginEdit += (_, _) => BeginEdit?.Invoke(this, EventArgs.Empty);
        propertiesEditor.EndEdit += (_, _) => EndEdit?.Invoke(this, EventArgs.Empty);
        Content = propertiesEditor;
    }

}
