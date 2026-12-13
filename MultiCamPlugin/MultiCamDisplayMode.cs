using System.ComponentModel.DataAnnotations;

namespace MultiCamPlugin;

public enum MultiCamDisplayMode
{
    [Display(Name = "1画面")]
    SingleScreen,

    [Display(Name = "画面分割")]
    ScreenSplit,

    [Display(Name = "複数画面")]
    MultiScreen,
}
