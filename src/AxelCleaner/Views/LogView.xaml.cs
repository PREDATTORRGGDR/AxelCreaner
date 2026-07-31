using System.Collections.Specialized;
using System.Windows.Controls;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Views;

public partial class LogView : UserControl
{
    public LogView()
    {
        InitializeComponent();

        Log.Entries.CollectionChanged += OnEntriesChanged;
        Unloaded += (_, _) => Log.Entries.CollectionChanged -= OnEntriesChanged;
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        if (AutoScroll.IsChecked != true) return;

        // The new item is not laid out yet; queue the scroll behind the render pass.
        Dispatcher.BeginInvoke(new Action(() => Scroller.ScrollToEnd()),
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }
}
