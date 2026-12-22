using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HfsReader.Services;

namespace HfsReader.Views;

public partial class Dialog : Window
{
    private int _choice = -1; private Func<string, string?>? _validate;
    private Dialog(Window? owner, string title, string message, params (string Text, string Style)[] buttons)
    {
        InitializeComponent();
        if (owner is { IsLoaded: true }) Owner = owner; else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title; Heading.Text = title; Message.Text = message; if (message.Length == 0) Message.Visibility = Visibility.Collapsed;
        for (int i = 0; i < buttons.Length; i++)
        {
            int n = i; var b = new Button { Content = buttons[i].Text, Margin = new(8, 0, 0, 0), IsCancel = i == 0, IsDefault = i == buttons.Length - 1 };
            if (buttons[i].Style.Length > 0) b.SetResourceReference(StyleProperty, buttons[i].Style);
            b.Click += (_, _) => { if (n == buttons.Length - 1 && _validate?.Invoke(Input.Text) is { } why) { Problem.Text = why; Problem.Visibility = Visibility.Visible; return; } _choice = n; DialogResult = true; };
            Buttons.Children.Add(b);
        }
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
    }
    public static void Tell(Window? o, string title, string message) => new Dialog(o, title, message, ("OK", "Primary")).ShowDialog();
    public static bool Confirm(Window? o, string title, string message, string yes, bool danger = false, string no = "Cancel") { var d = new Dialog(o, title, message, (no, ""), (yes, danger ? "DangerButton" : "Primary")); if (danger) ((Button)d.Buttons.Children[1]).IsDefault = false; d.ShowDialog(); return d._choice == 1; }
    /// <summary>Returns the index of the chosen button; the first one also means "closed".</summary>
    public static int Choose(Window? o, string title, string message, params string[] options)
    {
        var d = new Dialog(o, title, message, options.Select((t, i) => (t, i == options.Length - 1 ? "Primary" : "")).ToArray()); d.ShowDialog(); return Math.Max(0, d._choice);
    }
    public static string? Ask(Window? o, string title, string label, string value, string yes, Func<string, string?> validate, bool selectStem = false)
    {
        var d = new Dialog(o, title, "", ("Cancel", ""), (yes, "Primary")) { _validate = validate };
        d.Input.Visibility = Visibility.Visible; d.Input.Text = value; System.Windows.Automation.AutomationProperties.SetName(d.Input, label);
        d.Loaded += (_, _) => { d.Input.Focus(); int dot = value.LastIndexOf('.'); if (selectStem && dot > 0) d.Input.Select(0, dot); else d.Input.SelectAll(); };
        d.ShowDialog(); return d._choice == 1 ? d.Input.Text.Trim() : null;
    }
    public static (Conflict, bool All) AskConflict(Window? o, string name, bool toDrive)
    {
        var d = new Dialog(o, $"“{name}” already exists", toDrive ? "The folder on the drive already has a file with this name." : "The folder on your PC already has a file with this name.", ("Stop", ""), ("Skip", ""), ("Replace", "DangerButton"), ("Keep both", "Primary"));
        d.All.Visibility = Visibility.Visible; d.ShowDialog();
        return (d._choice switch { 1 => Conflict.Skip, 2 => Conflict.Replace, 3 => Conflict.KeepBoth, _ => Conflict.Cancel }, d.All.IsChecked == true);
    }
}
