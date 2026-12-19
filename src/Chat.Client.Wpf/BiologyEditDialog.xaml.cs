using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>
/// Biology editor dialog (own profile only). Edits birth date
/// (dd/MM/yyyy), gender, address and phone, plus the
/// "share with friends" toggle. Lưu sends ONE users.update_profile
/// request carrying all fields; the dialog closes only when the
/// server confirms success — on failure the draft stays editable and
/// the error is shown. Hủy (or the close button) discards everything.
/// </summary>
public partial class BiologyEditDialog : Window
{
    private readonly IChatTransport _connection;
    private readonly string _displayName;

    /// <summary>The server-confirmed result of the last successful
    /// save; null until then. ProfileWindow reads this to refresh its
    /// summary rows.</summary>
    public Contracts.UsersProfileResult? SavedResult { get; private set; }

    public BiologyEditDialog(
        IChatTransport connection,
        string displayName,
        string? birthDate,
        string? gender,
        string? address,
        string? phoneNumber)
    {
        InitializeComponent();

        _connection = connection;
        _displayName = displayName;

        BirthDateBox.Text = birthDate ?? "";
        AddressBox.Text = address ?? "";
        PhoneBox.Text = phoneNumber ?? "";
        ShareBioCheckBox.IsChecked = false;

        // Preselect the saved gender only when it exactly matches one
        // of the three supported options. An unset or unrecognized
        // value leaves all three unselected — it is never silently
        // remapped (e.g. to "Khác") and never overwritten unless the
        // user explicitly picks an option.

        Owner = Application.Current.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive);

        switch (gender)
        {
            case "Nam":
                GenderMaleRadio.IsChecked = true;
                break;
            case "Nữ":
                GenderFemaleRadio.IsChecked = true;
                break;
            case "Khác":
                GenderOtherRadio.IsChecked = true;
                break;
        }
    }

    /// <summary>
    /// Shows the dialog as a modal and returns true only when a save
    /// was confirmed by the server.
    /// </summary>
    public async Task<bool?> ShowDialogWithSaveAsync()
    {
        bool? result = ShowDialog();
        return await Task.FromResult(result);
    }

    private async void SaveBiologyButton_Click(
        object sender, RoutedEventArgs e)
    {
        string birthDate = BirthDateBox.Text.Trim();
        string address = AddressBox.Text.Trim();
        string phone = PhoneBox.Text.Trim();

        // Radio selection → server value. No selection sends null
        // ("unchanged" on the wire), preserving the unset/clear
        // behavior without a fourth option.
        string? gender =
            GenderMaleRadio.IsChecked == true ? "Nam" :
            GenderFemaleRadio.IsChecked == true ? "Nữ" :
            GenderOtherRadio.IsChecked == true ? "Khác" : null;

        // Client-side pre-checks (the server re-validates everything).
        if (birthDate.Length > 0 &&
            !DateOnly.TryParseExact(
                birthDate, "dd/mm/yyyy",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _))
        {
            StatusText.Text = "Ngày sinh phải dùng định dạng dd/mm/yyyy.";
            return;
        }

        if (phone.Length > 0 &&
            phone.Any(c =>
                char.IsControl(c) ||
                !(char.IsDigit(c) || c is '+' or '-' or '(' or ')' or ' ')))
        {
            StatusText.Text =
                "Số điện thoại chỉ được chứa chữ số và các ký tự + - ( ) và dấu cách.";
            return;
        }

        SaveBiologyButton.IsEnabled = false;
        StatusText.Text = "";

        try
        {
            Contracts.UsersProfileResult result =
                await _connection.UpdateBiologyAsync(
                    _displayName,
                    birthDate.Length == 0 ? null : birthDate,
                    gender,
                    address.Length == 0 ? null : address,
                    phone.Length == 0 ? null : phone,
                    ShareBioCheckBox.IsChecked == true);

            if (!result.Success)
            {
                StatusText.Text = result.Message;
                return; // Keep the dialog open with the draft intact.
            }

            SavedResult = result;
            DialogResult = true;
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            StatusText.Text = "Không lưu được thông tin. Vui lòng thử lại.";
        }
        finally
        {
            SaveBiologyButton.IsEnabled = _connection.IsConnected;
        }
    }
}
