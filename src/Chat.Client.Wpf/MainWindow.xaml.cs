/*
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameTextBox.Text.Trim();
        string password = PasswordInput.Password;

        if (string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password))
        {
            StatusTextBlock.Text =
                "Vui lòng nhập tên tài khoản và mật khẩu.";
            return;
        }

        StatusTextBlock.Foreground =
            System.Windows.Media.Brushes.DarkOrange;

        StatusTextBlock.Text =
            "Giao diện đã nhận thông tin. Chưa kết nối server.";
    }

    private void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        StatusTextBlock.Foreground =
            System.Windows.Media.Brushes.DarkOrange;

        StatusTextBlock.Text =
            "Chức năng đăng ký sẽ được kết nối ở bước tiếp theo.";
    }
}*/


using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Chat.Client.Core;
using Chat.Client.Infrastructure;

namespace Chat.Client.Wpf;

public partial class MainWindow : Window
{
    private IChatTransport? _connection;
    private bool _connectionTransferred;

    public MainWindow()
    {
        InitializeComponent();
        UpdateThemeToggleLabel();
    }

    /// <summary>
    /// Adopts a still-open connection handed back by ChatWindow after a
    /// successful logout. The connection is already connected; the user
    /// can log in again on it without a new TLS handshake.
    /// </summary>
    internal void AdoptConnection(IChatTransport connection)
    {
        _connection = connection;
        _connectionTransferred = false;
        ShowStatus("Đã đăng xuất. Vui lòng đăng nhập lại.", isError: false);
    }

    private async void LoginButton_Click(
        object sender, RoutedEventArgs e)
    {
        string username = UsernameTextBox.Text.Trim();
        string password = PasswordInput.Password;

        if (string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrEmpty(password))
        {
            ShowStatus("Vui lòng nhập tên tài khoản và mật khẩu.");
            return;
        }

        SetBusy(true);

        try
        {
            IChatTransport connection = await GetConnectionAsync();

            AuthResponse result = await connection.AuthenticateAsync(
                "auth.login", username, password);

            if (!result.Success)
            {
                ShowStatus($"Đăng nhập thất bại: {result.Message}");
                return;
            }

            string authenticatedUsername = result.Username ?? username;

            // Chuyển quyền sở hữu kết nối sang cửa sổ chat.
            _connectionTransferred = true;
            _connection = null;

            var chatWindow = new ChatWindow(
                connection, authenticatedUsername);

            chatWindow.Closed += (_, _) => Close();

            chatWindow.Show();
            Hide();
        }
        catch (AuthenticationException)
        {
            ShowStatus(
                "Không xác thực được chứng chỉ TLS của server. " +
                "Hãy kiểm tra chứng chỉ và tên máy chủ.");
        }
        catch (TimeoutException)
        {
            ShowStatus("Server không phản hồi kịp thời.");
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Kết nối đã bị hủy.");
        }
        catch (SocketException)
        {
            ShowStatus(
                "Không kết nối được server. Hãy kiểm tra server và cổng 5000.");
            await ResetConnectionAsync();
        }
        catch (IOException)
        {
            ShowStatus("Kết nối bị gián đoạn. Hãy thử lại.");
            await ResetConnectionAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"Có lỗi: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// POST-M6 Bug 1: Enter submits the login form (also wired via
    /// IsDefault on LoginButton); Escape clears the status message.
    /// </summary>
    private void LoginInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ShowStatus(string.Empty);
        }
        // Enter is handled by LoginButton (IsDefault=True).
    }

    /// <summary>
    /// POST-M6 Bug 1: registration moved to a dedicated window with a
    /// password-confirmation field. This button only opens that window;
    /// the actual register + auto-login flow lives in
    /// <see cref="RegisterAndLoginAsync"/>.
    /// </summary>
    private async void RegisterButton_Click(
        object sender, RoutedEventArgs e)
    {
        // Duplicate-submission guard: ignore clicks while a previous
        // register/login flow is still in flight.
        if (RegisterButton.IsEnabled == false)
            return;

        var registerWindow = new RegisterWindow { Owner = this };

        bool? confirmed = registerWindow.ShowDialog();

        if (confirmed != true)
            return;

        await RegisterAndLoginAsync(
            registerWindow.RegisteredUsername,
            registerWindow.RegisteredPassword);
    }

    /// <summary>
    /// Registers a new account on the existing connection and, on
    /// success, immediately logs in on the same connection (the server
    /// allows a follow-up auth.login). On failure the connection is
    /// reset so the next attempt starts from a clean TLS session.
    /// </summary>
    private async Task RegisterAndLoginAsync(
        string username, string password)
    {
        SetBusy(true);

        try
        {
            IChatTransport connection = await GetConnectionAsync();

            AuthResponse result = await connection.AuthenticateAsync(
                "auth.register", username, password);

            if (!result.Success)
            {
                // POST-M6 Bug 1 follow-up: map server rejection codes to
                // Vietnamese instead of surfacing the raw English text.
                ShowStatus($"Đăng ký thất bại: {RegisterErrorToVietnamese(result.Code, result.Message)}");
                await ResetConnectionAsync();
                return;
            }

            ShowStatus(
                "Đăng ký thành công! Đang đăng nhập...",
                isError: false);

            // Server cho phép đăng nhập tiếp trên cùng kết nối.
            AuthResponse login = await connection.AuthenticateAsync(
                "auth.login", username, password);

            if (!login.Success)
            {
                ShowStatus(
                    $"Đăng ký thành công nhưng đăng nhập thất bại: {login.Message}");
                await ResetConnectionAsync();
                return;
            }

            string authenticatedUsername = login.Username ?? username;

            _connectionTransferred = true;
            _connection = null;

            var chatWindow = new ChatWindow(
                connection, authenticatedUsername);

            chatWindow.Closed += (_, _) => Close();

            chatWindow.Show();
            Hide();
        }
        catch (AuthenticationException)
        {
            ShowStatus("Không xác thực được chứng chỉ TLS của server.");
            await ResetConnectionAsync();
        }
        catch (TimeoutException)
        {
            ShowStatus("Server không phản hồi kịp thời.");
            await ResetConnectionAsync();
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Kết nối đã bị hủy.");
            await ResetConnectionAsync();
        }
        catch (SocketException)
        {
            ShowStatus(
                "Không kết nối được server. Hãy kiểm tra server và cổng 5000.");
            await ResetConnectionAsync();
        }
        catch (IOException)
        {
            ShowStatus("Kết nối bị gián đoạn. Hãy thử lại.");
            await ResetConnectionAsync();
        }
        catch (Exception)
        {
            // Never surface raw exception text to the user.
            ShowStatus("Không thể đăng ký. Vui lòng thử lại.");
            await ResetConnectionAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<IChatTransport> GetConnectionAsync()
    {
        if (_connection is { IsConnected: true })
            return _connection;

        await ResetConnectionAsync();

        IChatTransport connection = new TlsChatConnection();

        try
        {
            // Server đang chạy trên cùng máy.
            // Nếu server ở máy khác, đổi thành hostname/IP phù hợp.
            await connection.ConnectAsync("127.0.0.1", 5000);

            _connection = connection;
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task ResetConnectionAsync()
    {
        if (_connection is null)
            return;

        IChatTransport oldConnection = _connection;
        _connection = null;

        await oldConnection.DisposeAsync();
    }

    /// <summary>
    /// POST-M6 Bug 1 follow-up: maps auth.register rejection codes to
    /// Vietnamese feedback (mirrors the server codes in
    /// AuthenticationService.RegisterAsync).
    /// </summary>
    private static string RegisterErrorToVietnamese(
        string code, string serverMessage) => code switch
    {
        "invalid_username" =>
            "Tên tài khoản phải từ 3–32 ký tự, chỉ gồm chữ cái không dấu, chữ số, '_' hoặc '-'.",
        "invalid_password" =>
            "Mật khẩu phải có từ 12 đến 128 ký tự.",
        "username_taken" =>
            "Tên tài khoản đã tồn tại. Vui lòng chọn tên khác.",
        "already_authenticated" =>
            "Kết nối đã đăng nhập. Vui lòng khởi động lại ứng dụng.",
        "invalid_request" =>
            "Yêu cầu không hợp lệ. Vui lòng thử lại.",
        _ => string.IsNullOrWhiteSpace(serverMessage)
            ? "Không thể đăng ký. Vui lòng thử lại."
            : serverMessage
    };

    private void ShowStatus(string text, bool isError = true)
    {
        StatusTextBlock.Text = text;
        // M3-T5: theme-aware status colors (dynamic resource lookup so
        // the color follows the active theme).
        StatusTextBlock.SetResourceReference(
            TextBlock.ForegroundProperty,
            isError ? "ErrorTextBrush" : "SuccessAccentBrush");
    }

    /// <summary>
    /// M3-T5: runtime theme switch. Toggles Light/Dark, persists the
    /// choice locally and updates the button label. Client-only state:
    /// nothing is sent to the server.
    /// </summary>
    private void ThemeToggleButton_Click(
        object sender, RoutedEventArgs e)
    {
        ThemeManager.Toggle();
        UpdateThemeToggleLabel();
    }

    /// <summary>Shows the theme the button will switch TO.</summary>
    private void UpdateThemeToggleLabel()
    {
        ThemeToggleButton.Content = ThemeManager.Current == ThemeManager.Light
            ? "🌙 Chế độ tối"
            : "☀️ Chế độ sáng";
    }

    private void SetBusy(bool busy)
    {
        LoginButton.IsEnabled = !busy;
        RegisterButton.IsEnabled = !busy;
        UsernameTextBox.IsEnabled = !busy;
        PasswordInput.IsEnabled = !busy;

        LoginButton.Content = busy
            ? "Đang xử lý..."
            : "Đăng nhập";
    }

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        if (!_connectionTransferred)
            await ResetConnectionAsync();
    }
}
