using System;
using System.Windows;
using Chat.Client.Core;

namespace Chat.Client.Wpf;

/// <summary>
/// M5-T4 minimal entry dialog for group chat: asks for the GROUP
/// conversation id (and a display name) and opens a GroupChatWindow.
/// A full group conversation list is out of M5-T4 scope (group
/// history/listing is M5-T5); this keeps the UI entry point minimal
/// while the messaging path itself is fully implemented.
/// </summary>
public partial class GroupChatEntryWindow : Window
{
    private readonly IChatTransport _connection;
    private readonly string _myUsername;

    public GroupChatEntryWindow(IChatTransport connection, string myUsername)
    {
        InitializeComponent();

        _connection = connection;
        _myUsername = myUsername;
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (!long.TryParse(ConversationIdTextBox.Text.Trim(), out long conversationId) ||
            conversationId <= 0)
        {
            StatusHint();
            return;
        }

        string groupName = GroupNameTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(groupName))
        {
            groupName = $"Nhóm #{conversationId}";
        }

        var window = new GroupChatWindow(
            _connection, _myUsername, groupName, conversationId)
        {
            Owner = this.Owner ?? this
        };

        window.Show();
        Close();
    }

    private void StatusHint()
    {
        MessageBox.Show(
            this,
            "Vui lòng nhập mã cuộc trò chuyện nhóm hợp lệ.",
            "Mở chat nhóm",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
