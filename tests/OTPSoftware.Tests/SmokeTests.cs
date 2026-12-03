using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Models;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SmokeTests
{
    [Fact]
    public async Task CoreAndAppAssemblies_AndWpfStaDispatcher_AreOperational()
    {
        // Initialize WPF pack URI and verify Strings.en.xaml loads cleanly into a reusable ResourceDictionary.
        Assert.Equal(
            "OTP Log Monitor - Realtime Multi-Machine Dashboard",
            WpfStaTestHelper.EnglishStringsDictionary["Window_Title"] as string);

        // Verify OTPSoftware.Core public model and InternalsVisibleTo access.
        var unit = new UnitRecord
        {
            Index = 1,
            Source = "Machine1",
            PanelName = "PANEL_001",
            PassCount = 1,
            TotalRuns = 1
        };
        Assert.Equal("PANEL_001", unit.PanelName);
        Assert.False(unit.IsNg);
        Assert.NotNull(OtpJsonContext.Default.UserState);

        // Verify OTPSoftware.App public service and InternalsVisibleTo access.
        var localization = new LocalizationService("en");
        Assert.Equal("en", localization.CurrentLanguage);
        Assert.Equal("OTP Log Monitor - Realtime Multi-Machine Dashboard", localization.Get("Window_Title"));

        string resolvedRoot = OTPSoftware.App.App.ResolveAppRootDirCore(
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory(),
            explicitRootDir: null);
        Assert.False(string.IsNullOrWhiteSpace(resolvedRoot));

        // Verify synchronous Action execution on the shared STA Dispatcher.
        ApartmentState actionApartment = ApartmentState.Unknown;
        await WpfStaTestHelper.RunAsync(() =>
        {
            actionApartment = Thread.CurrentThread.GetApartmentState();
            Assert.Same(WpfStaTestHelper.Dispatcher, Dispatcher.CurrentDispatcher);
        });
        Assert.Equal(ApartmentState.STA, actionApartment);

        // Verify asynchronous Func<Task> execution preserves the STA Dispatcher and creates WPF controls.
        await WpfStaTestHelper.RunAsync(async () =>
        {
            await Task.Yield();
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            Assert.Same(WpfStaTestHelper.Dispatcher, Dispatcher.CurrentDispatcher);
            Assert.IsType<DispatcherSynchronizationContext>(SynchronizationContext.Current);

            var comboBox = new ComboBox();
            comboBox.Items.Add("en");
            comboBox.SelectedIndex = 0;
            Assert.Equal("en", comboBox.SelectedItem as string);
        });
    }
}
