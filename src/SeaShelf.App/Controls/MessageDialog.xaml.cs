using System.Windows;

namespace SeaShelf.App.Controls;

public partial class MessageDialog : Window
{
    public MessageDialog(string title, string message, bool confirmation)
    {
        InitializeComponent();
        Title = title;
        Message.Text = message;
        CancelButton.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
        AcceptButton.IsDefault = !confirmation;
        CancelButton.IsDefault = confirmation;
        Loaded += (_, _) => (confirmation ? CancelButton : AcceptButton).Focus();
    }

    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
