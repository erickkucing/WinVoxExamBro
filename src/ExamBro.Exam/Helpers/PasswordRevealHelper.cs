using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace ExamBro.WpfHelpers;

/// <summary>
/// Coordinates bidirectional synchronization, caret placement, focus restoration,
/// and accessible state updates between a <see cref="PasswordBox"/>, its paired reveal
/// <see cref="TextBox"/>, and a show/hide <see cref="ToggleButton"/>.
/// </summary>
public sealed class PasswordRevealBinding
{
    private readonly PasswordBox _passwordBox;
    private readonly TextBox _revealTextBox;
    private readonly ToggleButton _toggleButton;
    private readonly Action? _onInputChanged;
    private readonly Action? _onEnterPressed;
    private readonly string? _fieldLabel;
    private bool _isSyncing;
    private bool _isResetting;
    private bool _activatedByPointer;

    private PasswordRevealBinding(
        PasswordBox passwordBox,
        TextBox revealTextBox,
        ToggleButton toggleButton,
        Action? onInputChanged,
        Action? onEnterPressed,
        string? fieldLabel)
    {
        _passwordBox = passwordBox;
        _revealTextBox = revealTextBox;
        _toggleButton = toggleButton;
        _onInputChanged = onInputChanged;
        _onEnterPressed = onEnterPressed;
        _fieldLabel = string.IsNullOrWhiteSpace(fieldLabel)
            ? AutomationProperties.GetName(_passwordBox)?.Trim()
            : fieldLabel.Trim();

        _passwordBox.PasswordChanged += OnPasswordChanged;
        _revealTextBox.TextChanged += OnRevealTextChanged;
        _passwordBox.KeyDown += OnKeyDown;
        _revealTextBox.KeyDown += OnKeyDown;
        _toggleButton.PreviewMouseLeftButtonDown += OnTogglePreviewMouseLeftButtonDown;
        _toggleButton.PreviewMouseLeftButtonUp += OnTogglePreviewMouseLeftButtonUp;
        _toggleButton.PreviewTouchDown += OnTogglePreviewTouchDown;
        _toggleButton.PreviewTouchUp += OnTogglePreviewTouchUp;
        _toggleButton.PreviewKeyDown += OnTogglePreviewKeyDown;
        _toggleButton.LostKeyboardFocus += OnToggleLostKeyboardFocus;
        _toggleButton.Checked += OnToggleChecked;
        _toggleButton.Unchecked += OnToggleUnchecked;

        UpdateToggleAccessibility(revealed: false);
    }

    public static PasswordRevealBinding Bind(
        PasswordBox passwordBox,
        TextBox revealTextBox,
        ToggleButton toggleButton,
        Action? onInputChanged = null,
        Action? onEnterPressed = null,
        string? fieldLabel = null)
    {
        return new PasswordRevealBinding(passwordBox, revealTextBox, toggleButton, onInputChanged, onEnterPressed, fieldLabel);
    }

    public string GetPassword() =>
        _toggleButton.IsChecked == true ? _revealTextBox.Text : _passwordBox.Password;

    public void Clear()
    {
        _isSyncing = true;
        try
        {
            _passwordBox.Password = string.Empty;
            _revealTextBox.Text = string.Empty;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    public void Reset()
    {
        _isResetting = true;
        try
        {
            if (_toggleButton.IsChecked == true)
            {
                _toggleButton.IsChecked = false;
            }
            else
            {
                _revealTextBox.Visibility = Visibility.Collapsed;
                _passwordBox.Visibility = Visibility.Visible;
                UpdateToggleAccessibility(revealed: false);
            }

            Clear();
        }
        finally
        {
            _isResetting = false;
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            Reset();
        }

        _passwordBox.IsEnabled = enabled;
        _revealTextBox.IsEnabled = enabled;
        _toggleButton.IsEnabled = enabled;
    }

    public void SelectAllAndFocus()
    {
        if (_toggleButton.IsChecked == true)
        {
            _revealTextBox.SelectAll();
            FocusElement(_revealTextBox);
        }
        else
        {
            _passwordBox.SelectAll();
            FocusElement(_passwordBox);
        }
    }

    public void FocusActive()
    {
        if (_toggleButton.IsChecked == true)
        {
            _revealTextBox.CaretIndex = _revealTextBox.Text.Length;
            FocusElement(_revealTextBox);
        }
        else
        {
            FocusElement(_passwordBox);
        }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _onInputChanged?.Invoke();
    }

    private void OnRevealTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing) return;

        _isSyncing = true;
        try
        {
            _passwordBox.Password = _revealTextBox.Text;
        }
        finally
        {
            _isSyncing = false;
        }

        _onInputChanged?.Invoke();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _onEnterPressed != null && _passwordBox.IsEnabled)
        {
            e.Handled = true;
            _onEnterPressed.Invoke();
        }
    }

    private void OnTogglePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _activatedByPointer = true;

    private void OnTogglePreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => SchedulePointerFlagClear();

    private void OnTogglePreviewTouchDown(object? sender, TouchEventArgs e) => _activatedByPointer = true;

    private void OnTogglePreviewTouchUp(object? sender, TouchEventArgs e) => SchedulePointerFlagClear();

    private void OnTogglePreviewKeyDown(object sender, KeyEventArgs e) => _activatedByPointer = false;

    private void OnToggleLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => _activatedByPointer = false;

    private void SchedulePointerFlagClear()
    {
        _toggleButton.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _activatedByPointer = false);
    }

    private bool ConsumeShouldRefocusInput()
    {
        bool activatedByPointer = _activatedByPointer;
        _activatedByPointer = false;
        // Preserve toggle focus on Space/Enter so repeated key presses toggle instead of typing into the reveal box.
        return !_isResetting && (activatedByPointer || !_toggleButton.IsKeyboardFocused);
    }

    private void OnToggleChecked(object sender, RoutedEventArgs e)
    {
        bool shouldRefocusInput = ConsumeShouldRefocusInput();

        _isSyncing = true;
        try
        {
            _revealTextBox.Text = _passwordBox.Password;
        }
        finally
        {
            _isSyncing = false;
        }

        _passwordBox.Visibility = Visibility.Collapsed;
        _revealTextBox.Visibility = Visibility.Visible;
        UpdateToggleAccessibility(revealed: true);

        if (shouldRefocusInput)
        {
            _revealTextBox.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                _revealTextBox.CaretIndex = _revealTextBox.Text.Length;
                FocusElement(_revealTextBox);
            });
        }
    }

    private void OnToggleUnchecked(object sender, RoutedEventArgs e)
    {
        bool shouldRefocusInput = ConsumeShouldRefocusInput();

        _isSyncing = true;
        try
        {
            _passwordBox.Password = _revealTextBox.Text;
            _revealTextBox.Text = string.Empty;
        }
        finally
        {
            _isSyncing = false;
        }

        _revealTextBox.Visibility = Visibility.Collapsed;
        _passwordBox.Visibility = Visibility.Visible;
        UpdateToggleAccessibility(revealed: false);

        if (shouldRefocusInput)
        {
            _passwordBox.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusElement(_passwordBox));
        }
    }

    private void UpdateToggleAccessibility(bool revealed)
    {
        string? effectiveLabel = string.IsNullOrWhiteSpace(_fieldLabel)
            ? AutomationProperties.GetName(_passwordBox)?.Trim()
            : _fieldLabel;
        string action = revealed ? "Sembunyikan" : "Tampilkan";
        string label = string.IsNullOrWhiteSpace(effectiveLabel)
            ? $"{action} kata sandi"
            : $"{action} {effectiveLabel}";

        _toggleButton.ToolTip = label;
        AutomationProperties.SetName(_toggleButton, label);
    }

    private static void FocusElement(IInputElement element)
    {
        if (element is FrameworkElement fe)
        {
            fe.Focus();
        }
        Keyboard.Focus(element);
    }
}
