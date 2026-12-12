using System.Windows;
using System.Windows.Input;

namespace czytAI_i_sluchAI_ai.PdfReader.Views;

public partial class PasswordDialog : Window
{
    public string Password { get; private set; } = string.Empty;

    public PasswordDialog(string fileName, string? errorMessage = null)
    {
        InitializeComponent();
        FileNameText.Text = fileName;

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            ErrorText.Text = errorMessage;
            ErrorText.Visibility = Visibility.Visible;
        }

        SourceInitialized += (_, _) => Native.WindowTitleBarHelper.ApplyDarkTitleBar(this, czytAI_i_sluchAI_ai.App.IsDarkTheme);
        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        Password = PasswordInput.Password;
        DialogResult = true;
    }

    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Password = PasswordInput.Password;
            DialogResult = true;
        }
    }
}
