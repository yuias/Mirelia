using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Mirelia.App.Services;
using Mirelia.AudioBridge;

namespace Mirelia.App.Dialogs;

/// <summary>
/// Playback settings (output device, exclusive mode, output sample rate,
/// resampler, ReplayGain) and
/// appearance settings (theme, font), grouped into tabs. Device and resampler
/// plugin enumeration runs on a throwaway engine instance so the dialog never
/// touches the playback engine.
/// </summary>
public partial class PreferencesDialog : Window
{
    private sealed record DeviceChoice(string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record FontChoice(string? Name, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RateChoice(uint? Rate, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ResamplerChoice(string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly SettingsService? _settings;

    /// <summary>XAML-loader constructor.</summary>
    public PreferencesDialog()
    {
        InitializeComponent();
    }

    /// <summary>Creates the dialog over the settings service.</summary>
    public PreferencesDialog(SettingsService settings)
        : this()
    {
        _settings = settings;

        var choices = new List<DeviceChoice> { new(null, "(System default)") };
        var resamplerChoices = new List<ResamplerChoice> { new(null, "Built-in") };
        try
        {
            using var engine = AudioEngine.Create();
            foreach (AudioDeviceInfo device in engine.EnumerateDevices())
            {
                choices.Add(new DeviceChoice(
                    device.Id,
                    $"{device.Name} — {device.NativeRate} Hz, {device.NativeChannels} ch"));
            }

            // The player service reports plugins that fail to register; here
            // only the ones that did are offered.
            DspPlugins.RegisterAll(engine);
            resamplerChoices.AddRange(engine.EnumerateDsp()
                .Where(plugin => plugin.Kind == DspKind.Resampler)
                .Select(plugin => new ResamplerChoice(plugin.Id, plugin.Name)));
        }
        catch (AudioEngineException)
        {
            // No backend: only the default entry is offered.
        }

        DeviceBox.ItemsSource = choices;
        DeviceBox.SelectedItem =
            choices.FirstOrDefault(c => c.Id == settings.Current.DeviceId) ?? choices[0];
        ExclusiveCheck.IsChecked = settings.Current.Exclusive;

        var rateChoices = new List<RateChoice> { new(null, "Same as source") };
        rateChoices.AddRange(AppSettings.SupportedOutputSampleRates
            .Select(rate => new RateChoice(rate, $"{rate} Hz")));
        RateBox.ItemsSource = rateChoices;
        RateBox.SelectedItem =
            rateChoices.FirstOrDefault(c => c.Rate == settings.Current.OutputSampleRate) ?? rateChoices[0];

        ResamplerBox.ItemsSource = resamplerChoices;
        ResamplerBox.SelectedItem =
            resamplerChoices.FirstOrDefault(c => c.Id == settings.Current.ResamplerPluginId) ?? resamplerChoices[0];
        ResamplerLabel.IsVisible = ResamplerBox.IsVisible = resamplerChoices.Count > 1;

        // Only the "(System default)" entry means nothing was enumerated, so
        // say so rather than offering controls that cannot do anything.
        bool noDevices = choices.Count == 1;
        NoDeviceNote.IsVisible = noDevices;
        DeviceBox.IsEnabled = !noDevices;
        ExclusiveCheck.IsEnabled = !noDevices;
        RateBox.IsEnabled = !noDevices;

        DitherCheck.IsChecked = settings.Current.DitherResampled;
        // CoreAudio takes float even in hog mode and does the integer
        // conversion itself, so the backend never dithers on macOS.
        DitherCheck.IsVisible = !OperatingSystem.IsMacOS();
        UpdateFixedRateEnabled();
        RateBox.SelectionChanged += (_, _) => UpdateFixedRateEnabled();

        RgBox.ItemsSource = new[] { ReplayGainMode.Off, ReplayGainMode.Track };
        RgBox.SelectedItem = settings.Current.ReplayGain;

        ThemeBox.ItemsSource = new[] { AppTheme.Auto, AppTheme.Light, AppTheme.Dark };
        ThemeBox.SelectedItem = settings.Current.Theme;

        var fontChoices = new List<FontChoice> { new(null, "(Default)") };
        fontChoices.AddRange(FontManager.Current.SystemFonts
            .Select(f => f.Name)
            .Distinct()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => new FontChoice(name, name)));
        FontFamilyBox.ItemsSource = fontChoices;
        FontFamilyBox.SelectedItem =
            fontChoices.FirstOrDefault(f => f.Name == settings.Current.FontFamily) ?? fontChoices[0];

        FontSizeBox.Value = (decimal)settings.Current.FontSize;
    }

    // Mirelia only resamples, and so only dithers or uses a resampler plugin,
    // under a fixed output rate.
    private void UpdateFixedRateEnabled()
    {
        bool fixedRate = RateBox.IsEnabled && (RateBox.SelectedItem as RateChoice)?.Rate is not null;
        DitherCheck.IsEnabled = fixedRate;
        ResamplerBox.IsEnabled = fixedRate;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (_settings is null)
        {
            Close(false);
            return;
        }

        // Copy from Current (not `new AppSettings`) so fields this dialog
        // does not manage, such as the persisted window placement, survive.
        _settings.Save(_settings.Current with
        {
            DeviceId = (DeviceBox.SelectedItem as DeviceChoice)?.Id,
            Exclusive = ExclusiveCheck.IsChecked == true,
            OutputSampleRate = (RateBox.SelectedItem as RateChoice)?.Rate,
            ResamplerPluginId = (ResamplerBox.SelectedItem as ResamplerChoice)?.Id,
            DitherResampled = DitherCheck.IsChecked == true,
            ReplayGain = RgBox.SelectedItem as ReplayGainMode? ?? ReplayGainMode.Off,
            Theme = ThemeBox.SelectedItem as AppTheme? ?? AppTheme.Auto,
            FontFamily = (FontFamilyBox.SelectedItem as FontChoice)?.Name,
            FontSize = (double?)FontSizeBox.Value ?? _settings.Current.FontSize,
        });
        Close(true);
    }
}
