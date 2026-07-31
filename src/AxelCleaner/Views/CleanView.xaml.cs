using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AxelCleaner.ViewModels;

namespace AxelCleaner.Views;

public partial class CleanView : UserControl
{
    public CleanView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is CleanViewModel old)
            old.LogTail.CollectionChanged -= OnTailChanged;

        if (e.NewValue is CleanViewModel vm)
            vm.LogTail.CollectionChanged += OnTailChanged;
    }

    private void OnTailChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        Dispatcher.BeginInvoke(new Action(() => OverlayLog.ScrollToEnd()), DispatcherPriority.ContextIdle);
    }
}
