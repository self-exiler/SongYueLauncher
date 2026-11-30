using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ComfyUiRocmLauncher.GUI.Controls;

/// <summary>Gallery 示例区：卡外标题 + 可交互的内容表面。模板见 Styles/Gallery.xaml。</summary>
public sealed class GalleryExample : ContentControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(string), typeof(GalleryExample), new PropertyMetadata(string.Empty));

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }
}
