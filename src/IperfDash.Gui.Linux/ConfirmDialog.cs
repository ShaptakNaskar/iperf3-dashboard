using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace IperfDash;

/// <summary>A small OK / Cancel question, styled like the rest of the app.</summary>
sealed class ConfirmDialog : Window
{
    ConfirmDialog(string title, string message, string okText)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var ok = new Button { Content = okText, IsDefault = true };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => Close(true);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        cancel.Classes.Add("ghost");
        cancel.Click += (_, _) => Close(false);

        Content = new StackPanel
        {
            Margin = new Thickness(20, 18, 20, 16),
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 13.5 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 18, 0, 0),
                    Children = { cancel, ok },
                },
            },
        };
    }

    public static Task<bool> ShowAsync(Window owner, string title, string message, string okText = "OK") =>
        new ConfirmDialog(title, message, okText).ShowDialog<bool>(owner);
}
