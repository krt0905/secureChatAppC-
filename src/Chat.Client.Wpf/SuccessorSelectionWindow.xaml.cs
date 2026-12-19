using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Wpf;

/// <summary>Row model for the successor-selection list: avatar
/// initial, presence dot, display name, presence text and a
/// single-selection radio state. The login username is carried for
/// the transfer call but NEVER rendered.</summary>
public sealed class SuccessorCandidateRow : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isSelected;

    /// <summary>Stable identity used by the transfer call — never
    /// displayed and never typed by the user.</summary>
    public string Username { get; }

    public string DisplayName { get; }

    public bool Online { get; }

    public SuccessorCandidateRow(string username, string displayName, bool online)
    {
        Username = username;
        DisplayName = string.IsNullOrWhiteSpace(displayName)
            ? username
            : displayName;
        Online = online;
    }

    public string Initial =>
        string.IsNullOrWhiteSpace(DisplayName)
            ? "?"
            : DisplayName.Trim()[..1].ToUpperInvariant();

    public string DetailLine => Online
        ? "Đang hoạt động"
        : "Ngoại tuyến";

    /// <summary>Single-selection radio state. Selecting another row
    /// deselects this one (RadioButton group behavior).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;

            _isSelected = value;
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(
                    nameof(IsSelected)));
        }
    }

    /// <summary>Presence dot color: green when online, gray when
    /// offline (frozen brushes — independent of the theme).</summary>
    public Brush PresenceBrush => Online
        ? Frozen(0x2E, 0xCC, 0x71)
        : Frozen(0x8A, 0x8A, 0x8A);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Group-management UI refinement: reusable member-selection window
/// for ownership transfer. Lists the ACTIVE members of the group
/// (avatar, presence dot, display name, presence text, circular
/// radio button on the right) and lets the current ADMIN pick
/// exactly ONE successor.
///
/// Rules enforced here:
/// - the current ADMIN (the caller) is NOT listed — they can never
///   select themselves;
/// - OFFLINE members remain selectable (eligibility is ACTIVE
///   membership, not presence);
/// - no login username, no ADMIN/MEMBER text badge is rendered;
/// - "Xác nhận" stays disabled until one member is selected;
/// - the selected member's STABLE identity (username resolved
///   server-side by the repository) is returned — never a
///   user-typed value.
///
/// Used for BOTH transfer modes:
/// A. "Chuyển quyền trưởng nhóm" (transfer only);
/// B. "Chuyển quyền và rời nhóm" (atomic transfer-and-leave).
/// The caller performs the actual server operation — this window
/// only selects the successor.
/// </summary>
public partial class SuccessorSelectionWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly long _conversationId;
    private readonly string _myUsername;

    private readonly ObservableCollection<SuccessorCandidateRow> _candidates = new();

    /// <summary>The selected successor's username, or null when the
    /// dialog was cancelled / nothing was selected.</summary>
    public string? SelectedUsername { get; private set; }

    public SuccessorSelectionWindow(
        IChatTransport connection,
        long conversationId,
        string groupName,
        string myUsername,
        string title)
    {
        InitializeComponent();

        _connection = connection;
        _conversationId = conversationId;
        _myUsername = myUsername;

        Title = title;
        TitleText.Text = title;

        MembersList.ItemsSource = _candidates;

        Loaded += async (_, _) => await LoadCandidatesAsync();
    }

    /// <summary>Static convenience: shows the dialog modally and
    /// returns the selected successor's username (null when
    /// cancelled).</summary>
    public static string? SelectSuccessor(
        Window? owner,
        IChatTransport connection,
        long conversationId,
        string groupName,
        string myUsername,
        string title)
    {
        var window = new SuccessorSelectionWindow(
            connection, conversationId, groupName, myUsername, title)
        {
            Owner = owner
        };

        return window.ShowDialog() == true
            ? window.SelectedUsername
            : null;
    }

    private async Task LoadCandidatesAsync()
    {
        StatusText.Visibility = Visibility.Collapsed;
        ConfirmButton.IsEnabled = false;

        try
        {
            Contracts.GroupsMembersResult result =
                await _connection.ListGroupMembersAsync(_conversationId);

            if (!result.Success)
            {
                ShowStatus(MemberErrorToVietnamese(
                    result.ErrorCode, result.Message));
                return;
            }

            _candidates.Clear();

            foreach (Contracts.GroupMemberItem m in result.Members)
            {
                // The current ADMIN is excluded — they can never be
                // their own successor. Everyone else (ADMIN role
                // cannot coexist in the single-ADMIN model, so this
                // is every ACTIVE MEMBER, online or offline) is
                // eligible.
                if (string.Equals(
                        m.Username, _myUsername, StringComparison.Ordinal))
                {
                    continue;
                }

                var row = new SuccessorCandidateRow(
                    m.Username,
                    string.IsNullOrWhiteSpace(m.DisplayName)
                        ? m.Username
                        : m.DisplayName,
                    m.Online);

                // Delayed-Confirm fix: the row's IsSelected change is
                // the SINGLE selection state — it drives the radio
                // (TwoWay binding), the row highlight and Confirm
                // enablement IMMEDIATELY, no matter whether the user
                // clicked the row body or the radio itself.
                row.PropertyChanged += Candidate_SelectionChanged;

                _candidates.Add(row);
            }

            if (_candidates.Count == 0)
            {
                ShowStatus(
                    "Nhóm không có thành viên nào khác để nhận quyền.");
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is InvalidOperationException ||
            ex is TimeoutException ||
            ex is ObjectDisposedException)
        {
            ShowStatus("Không tải được danh sách thành viên. Vui lòng thử lại.");
        }
    }

    /// <summary>Delayed-Confirm fix — ROOT CAUSE: Confirm's
    /// IsEnabled was only set by the row-body MouseLeftButtonDown
    /// handler. Clicking the RADIO directly never reached that
    /// handler (RadioButton/ButtonBase handles the mouse down and
    /// marks it handled before it bubbles to the row Grid), so the
    /// radio checked, the binding updated IsSelected — but Confirm
    /// stayed disabled and the ListBox highlight stayed on the
    /// previously clicked row (checked radio ≠ highlighted row).
    /// The user's "5–10 s" was them re-clicking until a row-body
    /// click finally enabled Confirm.
    ///
    /// Now EVERY selection change flows through this handler: the
    /// row that became selected clears the others, syncs the
    /// ListBox highlight to itself (highlight always agrees with
    /// the checked radio) and enables Confirm synchronously — no
    /// server request, timer, focus change or CommandManager requery
    /// involved. Deselection events (false) are ignored: the radio
    /// group's automatic uncheck of the previous row must never
    /// disable Confirm while a new row is being selected.</summary>
    private void Candidate_SelectionChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SuccessorCandidateRow.IsSelected) ||
            sender is not SuccessorCandidateRow row ||
            !row.IsSelected)
        {
            return;
        }

        // Exactly ONE successor: clear every other row.
        foreach (SuccessorCandidateRow other in _candidates)
        {
            if (!ReferenceEquals(other, row) && other.IsSelected)
            {
                other.IsSelected = false;
            }
        }

        // Row highlight agrees with the checked radio.
        if (!ReferenceEquals(MembersList.SelectedItem, row))
        {
            MembersList.SelectedItem = row;
        }

        ConfirmButton.IsEnabled = true;
    }

    private void Row_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SuccessorCandidateRow row })
        {
            // Single selection state — the PropertyChanged handler
            // above performs the clearing, highlight sync and Confirm
            // enablement.
            row.IsSelected = true;
        }
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        SuccessorCandidateRow? selected = _candidates
            .FirstOrDefault(c => c.IsSelected);

        if (selected is null)
            return;

        SelectedUsername = selected.Username;
        DialogResult = true;
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    /// <summary>Maps groups.members error codes to Vietnamese.</summary>
    private static string MemberErrorToVietnamese(
        string errorCode, string serverMessage) => errorCode switch
    {
        Contracts.GroupAddMemberStatus.Unauthorized =>
            "Phiên đăng nhập đã hết. Vui lòng đăng nhập lại.",
        Contracts.GroupAddMemberStatus.GroupNotFound =>
            "Nhóm không còn tồn tại.",
        Contracts.GroupAddMemberStatus.NotMember =>
            "Bạn không phải thành viên đang hoạt động của nhóm này.",
        Contracts.GroupAddMemberStatus.InvalidRequest =>
            "Yêu cầu không hợp lệ.",
        Contracts.GroupAddMemberStatus.Unavailable =>
            "Máy chủ tạm thời không phản hồi. Vui lòng thử lại.",
        _ => serverMessage
    };
}
