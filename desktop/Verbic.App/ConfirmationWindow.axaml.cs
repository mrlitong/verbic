using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
namespace Verbic;

public partial class ConfirmationWindow : Window
{
    readonly Func<string> title, action;
    readonly Func<string> description;
    internal bool Confirmed { get; private set; }
    internal bool Destructive { get; }
    internal ConfirmationWindow(Func<string> title, Func<string> description, Func<string> action, bool destructive = false)
    {
        this.title = title; this.description = description; this.action = action; Destructive = destructive;
        InitializeComponent();
        if (destructive && Application.Current?.TryFindResource("DangerPrimary", out var theme) == true && theme is ControlTheme danger)
            ApplyConfirmation.Theme = danger;
        Refresh();
        L10n.Instance.PropertyChanged += LanguageChanged;
        Closed += (_, _) => L10n.Instance.PropertyChanged -= LanguageChanged;
        Opened += (_, _) => CancelConfirmation.Focus();
    }
    void Refresh() { Title = Heading.Text = title(); Description.Text = description(); ApplyConfirmation.Content = action(); }
    void LanguageChanged(object? sender, PropertyChangedEventArgs e) => Refresh();
    void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
    void Confirm_Click(object? sender, RoutedEventArgs e) { Confirmed = true; Close(); }
    void Drag(object? sender, PointerPressedEventArgs e) { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); }
}
