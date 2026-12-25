using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShowCast.Core;
using ShowCast.ViewModels;

namespace ShowCast.Views;

public partial class TimecodeRecorderDialog : Window
{
    readonly TimecodeRecorderSettingsViewModel _vm;
    readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public TimecodeRecorderDialog(MainViewModel main)
    {
        InitializeComponent();
        _vm = new TimecodeRecorderSettingsViewModel(main);

        // ItemsSource before DataContext so SelectedIndex bindings land on populated lists.
        SourceTypeCombo.ItemsSource  = TimecodeRecorderSettingsViewModel.SourceTypes;
        AsioDriverCombo.ItemsSource  = _vm.AsioDrivers;
        OutputCombo.ItemsSource      = _vm.Outputs;
        AudioOutputCombo.ItemsSource = _vm.AudioOutputs;
        ContainerCombo.ItemsSource   = TimecodeRecorderSettingsViewModel.Containers;
        VideoCodecCombo.ItemsSource  = TimecodeRecorderSettingsViewModel.VideoCodecs;
        AudioCodecCombo.ItemsSource  = TimecodeRecorderSettingsViewModel.AudioCodecs;
        DataContext = _vm;

        _statusTimer.Tick += (_, _) => _vm.RefreshLiveStatus();
        _statusTimer.Start();
        _vm.RefreshLiveStatus();

        if (_vm.IsNdi) _ = RefreshNdiAsync();
        SourceTypeCombo.SelectionChanged += (_, _) =>
        {
            if (_vm.IsNdi && _vm.NdiSources.Count == 0) _ = RefreshNdiAsync();
        };
    }

    async Task RefreshNdiAsync()
    {
        RefreshNdiButton.IsEnabled = false;
        RefreshNdiButton.Content   = "Searching…";
        try
        {
            var found = await Task.Run(() => NdiLtcSource.ListSources(2000));
            _vm.SetNdiSources(found);
        }
        finally
        {
            RefreshNdiButton.IsEnabled = true;
            RefreshNdiButton.Content   = "Refresh";
        }
    }

    void OnRefreshNdi(object? sender, RoutedEventArgs e) => _ = RefreshNdiAsync();

    async void OnBrowseFolder(object? sender, RoutedEventArgs e)
    {
        var start = await StorageProvider.TryGetFolderFromPathAsync(_vm.Folder);
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Recording folder",
            SuggestedStartLocation = start,
        });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.Folder = path;
    }

    async void OnBrowseFfmpeg(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Locate ffmpeg.exe",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("ffmpeg") { Patterns = ["ffmpeg.exe", "*.exe"] }],
        });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.FfmpegPath = path;
    }

    void OnApply(object? sender, RoutedEventArgs e) => _vm.Apply();

    void OnOk(object? sender, RoutedEventArgs e) { _vm.Apply(); Close(); }

    void OnCancel(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _statusTimer.Stop();
        base.OnClosed(e);
    }
}
