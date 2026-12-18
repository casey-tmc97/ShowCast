using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using ShowCast.Core;
using ShowCast.ViewModels;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(ShowCast.Tests.Views.HeadlessTestApp))]

namespace ShowCast.Tests.Views;

public class HeadlessTestApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessTestApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

/// <summary>
/// Reproduces ScreenConfigDialog's device picker: a fresh OutputEditViewModel (the dialog
/// makes a new one each time it opens), a ComboBox bound to AvailableHardwareDevices /
/// HardwareDeviceIndex inside a panel shown only for Blackmagic/AJA, and the dialog's
/// "refresh devices when the type becomes Blackmagic" handler.
/// </summary>
public class HardwareDeviceComboTests
{
    static readonly List<string> Devices = new() { "DeckLink SDI (1)", "DeckLink SDI (2)" };

    static (Window win, ComboBox combo, OutputEditViewModel vm) OpenDialog()
    {
        var vm = new OutputEditViewModel();

        var combo = new ComboBox();
        combo.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(OutputEditViewModel.AvailableHardwareDevices)));
        combo.Bind(ComboBox.SelectedIndexProperty,
                   new Binding(nameof(OutputEditViewModel.HardwareDeviceIndex)) { Mode = BindingMode.TwoWay });

        var panel = new StackPanel { Children = { combo } };
        var visible = new MultiBinding { Converter = BoolConverters.Or };
        visible.Bindings.Add(new Binding(nameof(OutputEditViewModel.IsBlackmagic)));
        visible.Bindings.Add(new Binding(nameof(OutputEditViewModel.IsAja)));
        panel.Bind(Visual.IsVisibleProperty, visible);

        var win = new Window { Content = new StackPanel { Children = { panel }, DataContext = vm } };
        win.Show();

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OutputEditViewModel.IsBlackmagic) && vm.IsBlackmagic)
                Refresh(vm);
        };
        return (win, combo, vm);
    }

    static void Refresh(OutputEditViewModel vm)
    {
        vm.HardwareDevicesAreReal = true;
        vm.AvailableHardwareDevices = new List<string>(Devices); // new list each time, like EnumerateDevices
    }

    static void SelectOutput(OutputEditViewModel vm, OutputConfig cfg)
    {
        // Same order as ScreenConfigDialog.OnOutputSelected.
        Refresh(vm);
        vm.LoadFrom(cfg, 1);
    }

    [AvaloniaFact]
    public void Reopen_ShowsSavedDevice()
    {
        var cfg = new OutputConfig { Type = OutputType.Blackmagic, DeviceSerial = "DeckLink SDI (2)" };
        var (win, combo, vm) = OpenDialog();

        SelectOutput(vm, cfg);
        Dispatcher();

        Assert.Equal(1, vm.HardwareDeviceIndex);
        Assert.Equal(1, combo.SelectedIndex);
        Assert.Equal("DeckLink SDI (2)", combo.SelectedItem);
        win.UpdateLayout(); Dispatcher();
        Assert.Equal("DeckLink SDI (2)", combo.SelectionBoxItem);
        win.Close();
    }

    [AvaloniaFact]
    public void ChooseDevice_CloseAndReopen_KeepsIt()
    {
        var cfg = new OutputConfig { Type = OutputType.Blackmagic, DeviceSerial = "DeckLink SDI (1)" };

        var (win, combo, vm) = OpenDialog();
        SelectOutput(vm, cfg);
        Dispatcher();
        combo.SelectedIndex = 1;                  // user picks (2)
        vm.WriteTo(cfg);                          // dialog closes
        win.Close();
        Assert.Equal("DeckLink SDI (2)", cfg.DeviceSerial);

        var (win2, combo2, vm2) = OpenDialog();   // reopen
        SelectOutput(vm2, cfg);
        Dispatcher();
        Assert.Equal("DeckLink SDI (2)", combo2.SelectedItem);
        vm2.WriteTo(cfg);
        Assert.Equal("DeckLink SDI (2)", cfg.DeviceSerial);
        win2.Close();
    }

    static void Dispatcher()
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }
}
