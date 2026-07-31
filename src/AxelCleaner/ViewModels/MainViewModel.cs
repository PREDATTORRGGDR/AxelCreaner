using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;

namespace AxelCleaner.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    public MainViewModel()
    {
        Clean = new CleanViewModel();
        Dashboard = new DashboardViewModel(Clean);
        Deep = new DeepViewModel();
        Registry = new RegistryViewModel();
        Startup = new StartupViewModel();
        Services = new ServicesViewModel();
        Tasks = new TasksViewModel();
        Tweaks = new TweaksViewModel();
        Backups = new BackupViewModel();

        Clean.Cleaned += _ =>
        {
            Dashboard.RefreshDrives();
            Backups.Load();
        };

        OpenLogsCommand = new RelayCommand(() => Shell.Open(Log.CurrentFile));
        ClearLogCommand = new RelayCommand(Log.Clear);
    }

    public DeepViewModel Deep { get; }
    public DashboardViewModel Dashboard { get; }
    public CleanViewModel Clean { get; }
    public RegistryViewModel Registry { get; }
    public StartupViewModel Startup { get; }
    public ServicesViewModel Services { get; }
    public TasksViewModel Tasks { get; }
    public TweaksViewModel Tweaks { get; }
    public BackupViewModel Backups { get; }

    public System.Collections.ObjectModel.ObservableCollection<LogEntry> LogEntries => Log.Entries;

    public RelayCommand OpenLogsCommand { get; }
    public RelayCommand ClearLogCommand { get; }

    private int _selectedPage;
    public int SelectedPage
    {
        get => _selectedPage;
        set { if (Set(ref _selectedPage, value)) OnPageChanged(value); }
    }

    private readonly bool[] _loaded = new bool[10];

    /// <summary>Pages load their data the first time they are opened, not at start-up.</summary>
    private void OnPageChanged(int index)
    {
        if (index < 0 || index >= _loaded.Length || _loaded[index]) return;
        _loaded[index] = true;

        switch (index)
        {
            case 3: _ = Startup.LoadAsync(); break;
            case 4: _ = Services.LoadAsync(); break;
            case 5: _ = Tasks.LoadAsync(); break;
            case 6: Tweaks.Refresh(); break;
            case 7: Backups.Load(); break;
        }
    }

    public void Shutdown() => Dashboard.Stop();
}
