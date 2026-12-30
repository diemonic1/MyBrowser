using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

public sealed record SignInInput(string Name, string Password);

public sealed partial class DialogHost
{
    /// <summary>Name and password a site asks for before showing anything (<see cref="SiteSignIn"/>); null: "Cancel".</summary>
    /// <param name="insecure">The site is opened over http: the password goes unprotected.</param>
    /// <param name="failed">The previous answer did not fit.</param>
    public Task<SignInInput?> SignIn(string site, bool insecure, string? name, bool failed)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(L.T("site_sign_in.title", ("site", site))));
        stack.Children.Add(new TextBlock
        {
            Text = L.T("site_sign_in.text"), FontSize = 12.5, Margin = new Thickness(0, -6, 0, 14), TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Look.PopupMuted), FontFamily = Look.UiFont,
        });
        var nameBox = Field(stack, L.T("site_sign_in.name"), name ?? "");
        var passwordBox = PasswordField(stack, L.T("password.password"));
        void Warn(string text) => stack.Children.Add(new TextBlock
        {
            Text = text, FontSize = 12.5, Margin = new Thickness(0, -4, 0, 10), TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D)), FontFamily = Look.UiFont,
        });
        if (failed) Warn(L.T("site_sign_in.failed"));
        if (insecure) Warn(L.T("site_sign_in.insecure"));

        void Submit()
        {
            // With both empty the engine would show its own window.
            if (nameBox.Text.Length == 0 && passwordBox.Password.Length == 0) { nameBox.Focus(FocusState.Programmatic); return; }
            Finish(new SignInInput(nameBox.Text, passwordBox.Password), stack);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(ButtonOf(L.T("password.sign_in_button"), true, Submit));
        buttons.Children.Add(ButtonOf(L.T("common.cancel"), false, () => Finish(null, stack)));
        stack.Children.Add(buttons);
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            if (passwordBox.Password.Length == 0) passwordBox.Focus(FocusState.Programmatic);
            else Submit();
        };
        passwordBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            Submit();
        };
        _nextWidth = 420;
        return Run(stack, _ => { }, () => (object?)null, string.IsNullOrEmpty(name) ? nameBox : passwordBox)
            .ContinueWith(t => t.Result as SignInInput, TaskScheduler.FromCurrentSynchronizationContext());
    }
}
