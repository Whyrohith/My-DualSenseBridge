using System.ComponentModel;
using System.Runtime.CompilerServices;
using SDL3;

namespace DualSenseBridge.App;

public sealed class ControllerButtonState(string label, SDL.GamepadButton button) : INotifyPropertyChanged
{
    private bool _isPressed;

    public string Label { get; } = label;

    public SDL.GamepadButton Button { get; } = button;

    public bool IsPressed
    {
        get => _isPressed;
        set
        {
            if (_isPressed == value)
            {
                return;
            }

            _isPressed = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
