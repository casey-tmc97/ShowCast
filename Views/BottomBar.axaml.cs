using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ShowCast.ViewModels;

namespace ShowCast.Views;

public partial class BottomBar : UserControl
{
    public BottomBar() => InitializeComponent();

    // REC fires on press (ClickMode=Press); ignore a second press within half a second so a
    // double-click cannot start and immediately stop a recording.
    long _lastToggleTicks;

    MainViewModel? VM => DataContext as MainViewModel;

    // Refreshes the LTC readout and recording clock ~30 times a second.
    readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _statusTimer.Tick += OnStatusTick;
        _statusTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTick;
        base.OnDetachedFromVisualTree(e);
    }

    void OnStatusTick(object? sender, EventArgs e) => VM?.RefreshLiveStatus();

    void OnToggleRecording(object? sender, RoutedEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - _lastToggleTicks < 500) { Console.WriteLine("[Recorder] REC press ignored (double-click guard)"); return; }
        _lastToggleTicks = now;
        if (VM is null) { Console.WriteLine("[Recorder] REC pressed but the bottom bar has no view model"); return; }
        VM.ToggleRecording();
    }

    void OnAddSlide(object? sender, RoutedEventArgs e) => VM?.AddSlide();

    void OnGridView(object? sender, RoutedEventArgs e)
    {
        if (VM is not null) VM.ViewMode = PageViewMode.Grid;
    }

    void OnTableView(object? sender, RoutedEventArgs e)
    {
        if (VM is not null) VM.ViewMode = PageViewMode.Table;
    }
}
