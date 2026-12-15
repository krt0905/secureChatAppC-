using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Chat.Client.Wpf;

/// <summary>
/// POST-M6 Bug 1: dedicated registration form, separated from the login
/// window. Collects username + password + password confirmation.
///
/// Responsibilities (client-side only):
/// - Validate empty fields and password/confirmation mismatch before any
///   server round-trip.
/// - Show clear Vietnamese validation errors.
/// - Both password fields are masked (PasswordBox).
/// - Prevent duplicate submissions while a request is in flight.
/// - Support Enter (submit) and Escape (cancel) keys.
/// - The confirmation password is NEVER sent to the server; only the
///   username and password cross the wire via the existing auth.register
///   message handled by MainWindow.
/// </summary>
public partial class RegisterWindow : Window
{
    /// <summary>Trimmed username, valid only after DialogResult == true.</summary>
    public string RegisteredUsername { get; private set; } = string.Empty;

    /// <summary>Password, valid only after DialogResult == true.</summary>
    public string RegisteredPassword { get; private set; } = string.Empty;

    public RegisterWindow()
    {
        InitializeComponent();
        ShowStatus(string.Empty);
        Loaded += (_, _) => UsernameTextBox.Focus();
    }

    /// <summary>Enter submits the form; Escape cancels via IsCancel.</summary>
    private void RegisterInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            RegisterButton_Click(sender, e);
        }
    }

    private void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameTextBox.Text.Trim();
        string password = PasswordInput.Password;
        string confirmPassword = ConfirmPasswordInput.Password;

        if (string.IsNullOrWhiteSpace(username))
        {
            ShowStatus("Vui lòng nhập tên tài khoản.");
            UsernameTextBox.Focus();
            return;
        }

        // POST-M6 Bug 1 follow-up: mirror the server policy locally so
        // the user never sees a raw English server rejection. Server
        // policy (AuthValidation): 3-32 ASCII letters/digits/_/-.
        if (username.Length < 3 || username.Length > 32 ||
            !username.All(char.IsAsciiLetterOrDigit) &&
            username.Any(c => c != '_' && c != '-'))
        {
            ShowStatus("Tên tài khoản phải từ 3–32 ký tự, chỉ gồm chữ cái không dấu, chữ số, '_' hoặc '-'.");
            UsernameTextBox.SelectAll();
            UsernameTextBox.Focus();
            return;
        }

        if (string.IsNullOrEmpty(password))
        {
            ShowStatus("Vui lòng nhập mật khẩu.");
            PasswordInput.Focus();
            return;
        }

        // POST-M6 Bug 1 follow-up: the server requires 12-128
        // characters (AuthValidation.IsValidPassword). Validate here so
        // registration cannot fail with an English server message.
        if (password.Length < 12 || password.Length > 128)
        {
            ShowStatus("Mật khẩu phải có từ 12 đến 128 ký tự.");
            PasswordInput.SelectAll();
            PasswordInput.Focus();
            return;
        }

        if (string.IsNullOrEmpty(confirmPassword))
        {
            ShowStatus("Vui lòng nhập lại mật khẩu để xác nhận.");
            ConfirmPasswordInput.Focus();
            return;
        }

        if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
        {
            ShowStatus("Mật khẩu và xác nhận mật khẩu không khớp.");
            ConfirmPasswordInput.SelectAll();
            ConfirmPasswordInput.Focus();
            return;
        }

        RegisteredUsername = username;
        RegisteredPassword = password;
        DialogResult = true;
    }

    private void ShowStatus(string text)
    {
        StatusTextBlock.Text = text;
        StatusTextBlock.SetResourceReference(
            TextBlock.ForegroundProperty, "ErrorTextBrush");
    }
}
