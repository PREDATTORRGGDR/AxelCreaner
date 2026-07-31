using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AxelCleaner.Core.Deep;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.ViewModels;

namespace AxelCleaner.Views;

public partial class DeepView : UserControl
{
    public DeepView()
    {
        InitializeComponent();

        Map.NodeActivated += node => Vm?.Drill(node);
        Map.NodeHovered += node =>
        {
            if (Vm is null) return;
            Vm.HoverText = node is null
                ? ""
                : $"{node.FullPath}  —  {Humanize.Bytes(node.TotalSize)}" +
                  (node.IsDirectory ? $", файлов {node.FileCount:N0}" : "");
        };
    }

    private DeepViewModel? Vm => DataContext as DeepViewModel;

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        if (sender is not RadioButton { Tag: string raw }) return;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            Vm.Tab = index;
    }
}
