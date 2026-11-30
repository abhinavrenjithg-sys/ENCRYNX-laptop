using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;

namespace Encrynx.App;

/// <summary>Copy, download and delete for chats and single messages. Deleting only affects this PC.</summary>
public partial class MainWindow
{
    private void CreateShortcut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DesktopShortcut.Create())
                ShowToast("ENCRYNX shortcut added to the desktop and Start menu.");
            else
                ShowError("Run ENCRYNX.exe directly to add a shortcut.");
        }
        catch (Exception)
        {
            ShowError("The shortcut couldn't be created.");
        }
    }

    private void ChatMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private string ChatTitleText() => SelectedRoomCode is { } code ? $"Room {code}"
        : _selectedPeerId is { } id ? _store.GetContact(id)?.Name ?? id : "Chat";

    private string? BuildTranscript()
    {
        if (_selectedPeerId is not { } peerId)
            return null;
        StoredMessage[] messages = _store.GetMessages(peerId);
        if (messages.Length == 0)
            return null;

        string title = ChatTitleText();
        var text = new StringBuilder();
        text.AppendLine($"ENCRYNX chat · {title}");
        text.AppendLine($"Exported {DateTime.Now.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture)} · {messages.Length} messages");
        text.AppendLine();
        foreach (StoredMessage message in messages)
        {
            string who = message.Direction == MessageDirection.Outgoing ? "You" : message.SenderName ?? title;
            string time = message.Timestamp.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
            string body = message.MediaKind is null ? message.Text : $"[{message.Text}]";
            text.AppendLine($"[{time}] {who}: {body}");
        }
        return text.ToString();
    }

    private void CopyChat_Click(object sender, RoutedEventArgs e)
    {
        if (BuildTranscript() is not { } transcript)
        {
            ShowError("There are no messages to copy in this chat.");
            return;
        }
        if (TrySetClipboard(transcript))
            ShowToast("Chat copied to the clipboard.");
    }

    private void ExportChat_Click(object sender, RoutedEventArgs e)
    {
        if (BuildTranscript() is not { } transcript)
        {
            ShowError("There are no messages to download in this chat.");
            return;
        }
        string safe = string.Concat(ChatTitleText().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Download chat",
            FileName = $"ENCRYNX chat - {safe} - {DateTime.Now:yyyy-MM-dd}.txt",
            DefaultExt = ".txt",
            Filter = "Text file|*.txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, transcript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            ShowToast($"Chat saved to {Path.GetFileName(dialog.FileName)}. The file is not encrypted.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("The chat couldn't be saved there. Choose another folder.");
        }
    }

    private void DeleteChat_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPeerId is not { } peerId || _store.GetMessageCount(peerId) == 0)
        {
            ShowError("There are no messages to delete in this chat.");
            return;
        }
        if (MessageBox.Show(this,
                $"Delete all messages, photos and voice notes in “{ChatTitleText()}” from this PC?\n\nThis can't be undone. The other device keeps its copy.",
                "Delete chat", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            int removed = _store.DeleteConversation(peerId);
            ForgetThumbnails();
            RefreshAfterDelete();
            ShowToast($"Deleted {removed} message{(removed == 1 ? "" : "s")} from this PC.");
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException)
        {
            ShowError("The chat couldn't be deleted. Check access to your ENCRYNX data folder.");
        }
    }

    private static Guid? MenuMessageId(object sender) =>
        sender is MenuItem { DataContext: ChatBubble bubble } ? bubble.Id : null;

    private ChatBubble? MenuBubble(object sender) => sender is MenuItem { DataContext: ChatBubble bubble } ? bubble : null;

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (MenuBubble(sender) is { } bubble && TrySetClipboard(bubble.Text))
            ShowToast("Message copied.");
    }

    private void SaveMedia_Click(object sender, RoutedEventArgs e)
    {
        if (MenuBubble(sender) is not { } bubble)
            return;
        if (bubble.MediaKind is null)
        {
            ShowError("This message is text only. Use Copy text instead.");
            return;
        }
        byte[]? data = null;
        try { data = _store.ReadMedia(bubble.Id); }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException) { }
        if (data is null)
        {
            ShowError("This file is no longer available on this PC.");
            return;
        }
        bool photo = bubble.IsPhoto;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = photo ? "Save photo" : "Save voice note",
            FileName = $"ENCRYNX {(photo ? "photo" : "voice note")} {DateTime.Now:yyyy-MM-dd HHmmss}{(photo ? ".jpg" : ".m4a")}",
            Filter = photo ? "JPEG photo|*.jpg" : "Voice note|*.m4a"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            File.WriteAllBytes(dialog.FileName, data);
            ShowToast("Saved.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("The file couldn't be saved there. Choose another folder.");
        }
    }

    private void DeleteMessage_Click(object sender, RoutedEventArgs e)
    {
        if (MenuMessageId(sender) is not { } id || _selectedPeerId is not { } peerId)
            return;
        if (MessageBox.Show(this, "Delete this message from this PC? The other device keeps its copy.",
                "Delete message", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            if (_playingId == id)
                StopVoice();
            _store.DeleteMessage(peerId, id);
            _thumbnails.Remove(id);
            RefreshAfterDelete();
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException)
        {
            ShowError("The message couldn't be deleted.");
        }
    }

    private void RefreshAfterDelete()
    {
        _bubbles.Clear();
        RefreshMessages(scrollToEnd: true);
        if (SelectedRoomCode is null)
            RefreshChats();
        else
            RefreshRoomList();
    }

    private void ForgetThumbnails()
    {
        StopVoice();
        _thumbnails.Clear();
    }

    private bool TrySetClipboard(string text)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(40);
            }
        }
        ShowError("The clipboard is busy. Try again.");
        return false;
    }

    private void ShowToast(string text)
    {
        NoticeText.Text = text;
        _notifiedPeerId = null;
        MessageNotice.Visibility = Visibility.Visible;
        OpenNoticeButton.Visibility = Visibility.Collapsed;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_notifiedPeerId is null && NoticeText.Text == text)
                MessageNotice.Visibility = Visibility.Collapsed;
        };
        timer.Start();
    }
}
