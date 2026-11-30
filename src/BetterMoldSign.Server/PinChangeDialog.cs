using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public sealed partial class ConsentBroker
{
    public (byte[] Current, byte[] Replacement) RequestPinChange(X509Certificate2 certificate, string module) => dispatcher.Invoke(() =>
    {
        ApplyApplicationLanguage();
        var window = new Window { Title = AppText.Text("BetterMoldSign — change user PIN"), Width = 520, MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
        SigningWindowTheme.Apply(window, ApplicationTheme);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
            AppText.Text("Change the user PIN for the whole token containing this certificate?") + "\n\n" + AppText.Text("Subject: ") + certificate.Subject + "\n"
            + AppText.Text("Issuer: ") + certificate.Issuer + "\n" + AppText.Text("SHA-256: ") + certificate.GetCertHashString(HashAlgorithmName.SHA256) + "\n"
            + AppText.Text("Module: ") + module });
        PasswordBox Field(string caption)
        {
            var box = new PasswordBox { MaxLength = 256 };
            panel.Children.Add(new Label { Content = caption, Target = box });
            panel.Children.Add(box);
            return box;
        }
        var current = Field(AppText.Text("_Current PIN"));
        var replacement = Field(AppText.Text("_New PIN"));
        var confirm = Field(AppText.Text("C_onfirm new PIN"));
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(feedback);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(new Button { Content = AppText.Text("Cancel"), IsCancel = true, MinWidth = 80 });
        var submit = new Button { Content = AppText.Text("Change PIN"), MinWidth = 100, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(submit);
        panel.Children.Add(buttons);
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        window.Loaded += (_, _) => current.Focus();
        byte[] oldPin = [], newPin = [];
        bool approved = false;
        try
        {
            submit.Click += (_, _) =>
            {
                oldPin = ReadPin(current);
                newPin = ReadPin(replacement);
                byte[] repeated = ReadPin(confirm);
                try
                {
                    if (oldPin.Length > 0 && newPin.Length > 0 && CryptographicOperations.FixedTimeEquals(newPin, repeated))
                        window.DialogResult = true;
                    else
                    {
                        CryptographicOperations.ZeroMemory(oldPin);
                        CryptographicOperations.ZeroMemory(newPin);
                        feedback.Text = AppText.Text("Enter the current PIN and the same new PIN twice.");
                        current.Focus();
                    }
                }
                finally { CryptographicOperations.ZeroMemory(repeated); }
            };
            approved = window.ShowDialog() == true;
            if (!approved) throw new OperationCanceledException();
            return (oldPin, newPin);
        }
        finally
        {
            current.Clear(); replacement.Clear(); confirm.Clear();
            if (!approved) { CryptographicOperations.ZeroMemory(oldPin); CryptographicOperations.ZeroMemory(newPin); }
        }
    });
}
