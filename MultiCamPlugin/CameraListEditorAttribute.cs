using System.Windows;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;

namespace MultiCamPlugin;

public sealed class CameraListEditorAttribute : PropertyEditorAttribute2
{
    public CameraListEditorAttribute() => PropertyEditorSize = PropertyEditorSize.FullWidth;

    public override FrameworkElement Create() => new CameraListEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is not CameraListEditor editor) return;
        editor.ItemProperties = itemProperties;
        var first = itemProperties[0];
        editor.SetBinding(CameraListEditor.CamerasProperty,
            new Binding(first.PropertyInfo.Name) { Source = first.PropertyOwner, Mode = BindingMode.OneWay });
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is not CameraListEditor editor) return;
        editor.ItemProperties = null;
        BindingOperations.ClearBinding(editor, CameraListEditor.CamerasProperty);
    }
}
