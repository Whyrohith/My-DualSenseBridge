using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DualSenseBridge.Core;
using Microsoft.Win32;

namespace DualSenseBridge.App;

public partial class ActionRuleDialog : Window
{
    private string _flashHex = "#FFFFFF";
    private bool _draggingFlash;

    public ActionRule? ResultRule { get; private set; }

    public ActionRuleDialog(ActionRule? existing = null)
    {
        InitializeComponent();

        if (existing is not null)
        {
            Title = "Edit Action Rule";
            DialogTitleText.Text = "Edit Action Rule";
            SaveButton.Content = "Save Changes";
            ActionNameBox.Text = existing.Name;
            SelectComboTag(ButtonCombo, existing.Input.ToString());
            SelectComboTag(SoundCombo, existing.SpeakerCue.ToString());
            ThresholdSlider.Value = Math.Clamp(existing.AnalogThresholdPercent, 10, 100);
            CustomWavBox.Text = existing.CustomWavPath ?? string.Empty;
            LowSlider.Value = Math.Clamp(existing.RumbleLowPercent, 0, 100);
            HighSlider.Value = Math.Clamp(existing.RumbleHighPercent, 0, 100);
            DurationSlider.Value = Math.Clamp(existing.RumbleDurationMs, 0, 1000);
            FlashCheckBox.IsChecked = existing.FlashLightbar;
            _flashHex = string.IsNullOrWhiteSpace(existing.LightbarFlashHex) ? "#FFFFFF" : existing.LightbarFlashHex;
            EnabledCheckBox.IsChecked = existing.Enabled;
        }
        else
        {
            ButtonCombo.SelectedIndex = 0;
            SoundCombo.SelectedIndex = 1; // Gunshot default
        }

        UpdateConditionalPanels();
        UpdateSliderLabels();
        ApplyFlashColorVisuals(_flashHex);
        Loaded += (_, _) =>
        {
            PositionFlashThumb(_flashHex);
            ActionNameBox.Focus();
            ActionNameBox.SelectAll();
        };
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var input = ParseSelectedEnum(ButtonCombo, ControllerInputTrigger.R2Press);
        var cue = ParseSelectedEnum(SoundCombo, SpeakerCueKind.None);
        var name = string.IsNullOrWhiteSpace(ActionNameBox.Text) ? input.ToString() : ActionNameBox.Text.Trim();

        ResultRule = new ActionRule
        {
            Name = name,
            Input = input,
            AnalogThresholdPercent = (int)ThresholdSlider.Value,
            SpeakerCue = cue,
            CustomWavPath = cue == SpeakerCueKind.CustomWav && !string.IsNullOrWhiteSpace(CustomWavBox.Text)
                ? CustomWavBox.Text
                : null,
            RumbleLowPercent = (int)LowSlider.Value,
            RumbleHighPercent = (int)HighSlider.Value,
            RumbleDurationMs = (int)DurationSlider.Value,
            FlashLightbar = FlashCheckBox.IsChecked == true,
            LightbarFlashHex = _flashHex,
            Enabled = EnabledCheckBox.IsChecked == true
        };

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BrowseWav_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a .wav sound cue",
            Filter = "WAV audio (*.wav)|*.wav"
        };
        if (dialog.ShowDialog(this) == true)
        {
            CustomWavBox.Text = dialog.FileName;
        }
    }

    private void ButtonCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            UpdateConditionalPanels();
        }
    }

    private void SoundCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            UpdateConditionalPanels();
        }
    }

    private void FlashCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            UpdateConditionalPanels();
            PositionFlashThumb(_flashHex);
        }
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        UpdateSliderLabels();

    private void UpdateConditionalPanels()
    {
        var input = ParseSelectedEnum(ButtonCombo, ControllerInputTrigger.R2Press);
        ThresholdPanel.Visibility = input is ControllerInputTrigger.L2Hold or ControllerInputTrigger.R2Press
            ? Visibility.Visible
            : Visibility.Collapsed;

        var cue = ParseSelectedEnum(SoundCombo, SpeakerCueKind.None);
        CustomWavPanel.Visibility = cue == SpeakerCueKind.CustomWav
            ? Visibility.Visible
            : Visibility.Collapsed;

        FlashColorPanel.Visibility = FlashCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateSliderLabels()
    {
        if (ThresholdLabel is null || LowLabel is null || HighLabel is null || DurationLabel is null)
        {
            return;
        }

        ThresholdLabel.Text = $"{(int)ThresholdSlider.Value}%";
        LowLabel.Text = $"Low: {(int)LowSlider.Value}%";
        HighLabel.Text = $"High: {(int)HighSlider.Value}%";
        DurationLabel.Text = $"Duration: {(int)DurationSlider.Value} ms";
    }

    private void FlashBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _draggingFlash = true;
        FlashBar.CaptureMouse();
        UpdateFlashFromPointer(e.GetPosition(FlashBar).X);
        e.Handled = true;
    }

    private void FlashBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingFlash && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateFlashFromPointer(e.GetPosition(FlashBar).X);
        }
    }

    private void FlashBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingFlash)
        {
            _draggingFlash = false;
            FlashBar.ReleaseMouseCapture();
        }
    }

    private void UpdateFlashFromPointer(double x)
    {
        var width = Math.Max(1.0, FlashBar.ActualWidth);
        var ratio = Math.Clamp(x / width, 0.0, 1.0);
        var color = HsvToColor(ratio * 360.0);
        _flashHex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        ApplyFlashColorVisuals(_flashHex, ratio);
    }

    private void ApplyFlashColorVisuals(string hex, double? ratioOverride = null)
    {
        var (r, g, b) = DualSenseReportBuilder.ParseHexColor(hex);
        FlashSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        FlashHexLabel.Text = $"#{r:X2}{g:X2}{b:X2}";
        PositionFlashThumb(_flashHex, ratioOverride);
    }

    private void PositionFlashThumb(string hex, double? ratioOverride = null)
    {
        var width = FlashBar.ActualWidth > 0 ? FlashBar.ActualWidth : 280;
        var ratio = ratioOverride ?? HueFromHex(hex) / 360.0;
        var left = Math.Clamp(ratio * width - FlashThumb.Width / 2.0, -2.0, Math.Max(0.0, width - FlashThumb.Width + 2.0));
        Canvas.SetLeft(FlashThumb, left);
    }

    private static void SelectComboTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = ci;
                return;
            }
        }

        combo.SelectedIndex = 0;
    }

    private static TEnum ParseSelectedEnum<TEnum>(ComboBox combo, TEnum fallback) where TEnum : struct
    {
        if (combo.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<TEnum>(tag, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static double HueFromHex(string hex)
    {
        var (r8, g8, b8) = DualSenseReportBuilder.ParseHexColor(hex);
        double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 1e-5) return 0.6;
        double hue;
        if (Math.Abs(max - r) < 1e-5) hue = ((g - b) / delta) % 6.0;
        else if (Math.Abs(max - g) < 1e-5) hue = (b - r) / delta + 2.0;
        else hue = (r - g) / delta + 4.0;
        hue *= 60.0;
        return hue < 0 ? hue + 360.0 : hue;
    }

    private static Color HsvToColor(double hue)
    {
        hue = ((hue % 360.0) + 360.0) % 360.0;
        var x = 1.0 - Math.Abs((hue / 60.0) % 2.0 - 1.0);
        double r, g, b;
        if (hue < 60) (r, g, b) = (1, x, 0);
        else if (hue < 120) (r, g, b) = (x, 1, 0);
        else if (hue < 180) (r, g, b) = (0, 1, x);
        else if (hue < 240) (r, g, b) = (0, x, 1);
        else if (hue < 300) (r, g, b) = (x, 0, 1);
        else (r, g, b) = (1, 0, x);
        return Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }
}
