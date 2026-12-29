using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>The extension checkbox "Allow in incognito" with an explanation under it: in "About extension" and in settings.</summary>
internal static class IncognitoCheck
{
    /// <param name="about">Explain what the checkbox means (in settings it is written once under the list).</param>
    public static StackPanel Create(ExtensionEntry e, bool about)
    {
        var note = new TextBlock
        {
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted), FontFamily = Look.UiFont, Margin = new Thickness(0, 2, 0, 0),
        };
        void ShowNote()
        {
            var now = ExtensionsHub.IncognitoNote(e.Id);
            note.Text = string.Join("\n", new[] { now, about ? ExtensionsHub.IncognitoAbout : null }.Where(t => t != null));
            note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        var box = new CheckBox
        {
            Content = new TextBlock { Text = L.T("extensions.incognito.allow"), FontSize = 13, Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont },
            IsChecked = ExtensionsHub.IsIncognitoAllowed(e.Id), IsEnabled = IncognitoSession.Forbids(e.Id) == false, MinHeight = 28, Padding = new Thickness(8, 4, 0, 0),
        };
        box.Click += async (_, _) =>
        {
            try
            {
                var saving = ExtensionsHub.SetIncognitoAsync(e.Id, box.IsChecked == true);
                ShowNote();
                await saving;
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
        ShowNote();
        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(note);
        return panel;
    }
}
