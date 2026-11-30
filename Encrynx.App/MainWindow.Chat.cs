using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Encrynx.App.Bluetooth;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;

namespace Encrynx.App;

public partial class MainWindow
{
    private const int HistoryPageSize = 100;
    private readonly ObservableCollection<ChatBubble> _bubbles = [];
    private readonly Dictionary<string, string> _drafts = [];
    private string? _selectedPeerId;
    private string? _notifiedPeerId;
    private bool _updatingChats;
    private int _historyLimit = HistoryPageSize;
    private bool _atLatest = true;

    private void UpdateControls()
    {
        bool on = _bluetoothOn == true;
        BluetoothStatus.Text = _bluetoothOn is null ? "Checking Bluetooth…" : on ? "Bluetooth on" : "Bluetooth off";
        BluetoothDot.Fill = BrushFor(on ? "Teal" : "Muted");
        ListenStatus.Text = _listener.IsListening ? "Listening…" : on ? "Listener unavailable" : "Not listening";
        ListenPill.Background = BrushFor(_listener.IsListening ? "TealTint" : "QuietFill");
        ListenStatus.Foreground = BrushFor(_listener.IsListening ? "TealInk" : "Muted");
        PairedDevices.IsEnabled = on && _active is null && !_pairing;
        NearbyDevices.IsEnabled = PairedDevices.IsEnabled && !_scanning;
        RefreshButton.IsEnabled = !_scanning && !_pairing;
        RefreshButton.Content = _scanning ? "Scanning…" : "_Refresh";

        Contact? contact = _selectedPeerId is null ? null : _store.GetContact(_selectedPeerId);
        string? roomCode = SelectedRoomCode;
        bool isRoom = roomCode is not null;
        bool isDialing = _selectedPeerId is null && (_phase is LinkPhase.Connecting or LinkPhase.Handshaking);
        bool isSecure = IsConnectedChat();
        bool roomOnline = isRoom && _roomNetwork is { Running: true, LinkCount: > 0 };
        ChatsList.IsEnabled = !isDialing;
        ChatTitle.Text = isRoom ? $"Room {roomCode}" : isDialing ? _active!.Name : contact?.Name ?? "Direct chat";
        ConnectionStatus.Text = isRoom ? GetRoomStatus() : _phase switch
        {
            LinkPhase.Connecting => "Connecting",
            LinkPhase.Handshaking => "Handshaking",
            LinkPhase.Secure when isSecure => "Secure · AES-256-GCM",
            _ => "Not connected"
        };
        ConnectionDot.Fill = BrushFor(isSecure || roomOnline ? "Teal" : "Muted");
        VerifiedBadge.Visibility = contact is { Verified: true } ? Visibility.Visible : Visibility.Collapsed;
        DisconnectButton.IsEnabled = (isDialing || isSecure) && _active is not null
            && !_active.Cancellation.IsCancellationRequested;
        DisconnectButton.Visibility = isDialing || isSecure ? Visibility.Visible : Visibility.Collapsed;
        DisconnectButton.ToolTip = _active?.Channel is { } channel ? $"Disconnect from {channel.Peer.Name}" : null;
        RoomActions.Visibility = isRoom ? Visibility.Visible : Visibility.Collapsed;
        ChatMenuButton.IsEnabled = _selectedPeerId is not null;

        Composer.IsEnabled = !_closing && (isSecure || roomOnline);
        ComposerHint.Text = Composer.IsEnabled ? "Write a message…" : isRoom
            ? "Waiting for a nearby mesh device" : "Connect to send messages";
        ComposerKeys.Visibility = Composer.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateComposer();
        EmptyChat.Visibility = _bubbles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetupBluetoothButton.Visibility = !isDialing && (isRoom ? _roomNetwork is not { Running: true } : !on)
            && (contact is null || isRoom) && !_startingRooms ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = isRoom ? "Share the room code" : isDialing ? ConnectionStatus.Text
            : contact is null ? "Start a direct chat" : "No messages yet";
        EmptyDetail.Text = isRoom ? $"Nearby ENCRYNX users can join with {roomCode}. Anyone with the code can join."
            : isDialing ? "Keep ENCRYNX open on the other device while the secure link starts."
            : contact is null ? "Pair a phone or PC, open ENCRYNX on both devices, then select Connect."
            : isSecure ? "Write a message to start the conversation." : "Connect to this device to send a message.";
    }

    private Brush BrushFor(string key) => (Brush)FindResource(key);

    private bool IsConnectedChat() => !_closing && _phase == LinkPhase.Secure && _active?.Channel is { } channel
        && !_active.Cancellation.IsCancellationRequested && channel.Peer.Id == _selectedPeerId;

    private void RefreshChats()
    {
        _updatingChats = true;
        try
        {
            ChatRow[] chats = _store.GetContacts().Select(contact =>
            {
                int unread = _store.GetUnreadCount(contact.Id);
                string label = unread > 0 ? $"{unread} unread" : _active?.Channel?.Peer.Id == contact.Id ? "Connected" : "";
                return new ChatRow(contact.Id, contact.Name, label);
            }).ToArray();
            ChatsList.ItemsSource = chats;
            ChatsList.SelectedValue = _selectedPeerId;
            ChatsEmpty.Visibility = chats.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _updatingChats = false;
        }
    }

    private void Chats_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingChats && sender is ListBox { SelectedValue: string peerId })
            SelectChat(peerId);
    }

    private void SelectChat(string? peerId)
    {
        if (_selectedPeerId != peerId)
        {
            if (_selectedPeerId is not null)
                _drafts[_selectedPeerId] = Composer.Text;
            _selectedPeerId = peerId;
            Composer.Text = peerId is not null && _drafts.TryGetValue(peerId, out string? draft) ? draft : "";
            _bubbles.Clear();
            _historyLimit = HistoryPageSize;
            _atLatest = true;
            CopyRoomButton.Content = "Copy code";
        }

        _updatingChats = true;
        ChatsList.SelectedValue = SelectedRoomCode is null ? peerId : null;
        RoomsList.SelectedValue = SelectedRoomCode is null ? null : peerId;
        _updatingChats = false;
        RefreshMessages(scrollToEnd: true);
        _ = MarkVisibleChatReadAsync();
    }

    private void RefreshMessages(bool scrollToEnd = false)
    {
        StoredMessage[] messages = _selectedPeerId is null ? [] : _store.GetMessages(_selectedPeerId, _historyLimit);
        if (messages.Length != 0 && _bubbles.Count != 0 && _bubbles[0].Id != messages[0].Id)
        {
            int leading = _bubbles.TakeWhile(bubble => bubble.Id != messages[0].Id).Count();
            if (leading < _bubbles.Count)
            {
                for (int i = 0; i < leading; i++)
                    _bubbles.RemoveAt(0);
            }
        }
        for (int index = 0; index < messages.Length; index++)
        {
            StoredMessage message = messages[index];
            bool outgoing = message.Direction == MessageDirection.Outgoing;
            string time = message.Timestamp.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);
            string detail = outgoing ? $"{time} · {message.State}"
                : message.SenderName is { } name ? $"{name} · {time}" : time;
            string? kind = message.MediaKind;
            var bubble = new ChatBubble(message.Id, message.Text, detail, outgoing, kind,
                kind == MediaTransfer.KindImage ? ThumbnailFor(message.Id) : null, _playingId == message.Id);
            if (index >= _bubbles.Count)
                _bubbles.Add(bubble);
            else if (_bubbles[index] != bubble)
                _bubbles[index] = bubble;
        }
        while (_bubbles.Count > messages.Length)
            _bubbles.RemoveAt(_bubbles.Count - 1);
        LoadEarlierButton.Visibility = _selectedPeerId is { } selected && _store.GetMessageCount(selected) > messages.Length
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
        if (scrollToEnd && _bubbles.Count > 0)
            MessageList.ScrollIntoView(_bubbles[^1]);
    }

    private void LoadEarlier_Click(object sender, RoutedEventArgs e)
    {
        int count = _bubbles.Count;
        _historyLimit += HistoryPageSize;
        RefreshMessages();
        if (_bubbles.Count > count)
            MessageList.ScrollIntoView(_bubbles[Math.Max(0, _bubbles.Count - count - 1)]);
    }

    private void MessageList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (JumpLatestButton is null)
            return;
        bool nearEnd = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 24;
        bool reachedLatest = nearEnd && !_atLatest;
        _atLatest = nearEnd;
        JumpLatestButton.Visibility = nearEnd || _bubbles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (reachedLatest)
            _ = MarkVisibleChatReadAsync();
    }

    private void JumpLatest_Click(object sender, RoutedEventArgs e)
    {
        if (_bubbles.Count > 0)
            MessageList.ScrollIntoView(_bubbles[^1]);
    }

    private void Sidebar_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer { ScrollableHeight: > 0 } sidebar)
        {
            sidebar.ScrollToVerticalOffset(sidebar.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        }
    }

    private void Composer_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (RecordButton is not null)
            UpdateComposer();
    }

    private void UpdateComposer()
    {
        bool recording = _capture is not null;
        ComposerHint.Visibility = Composer.Text.Length == 0 && !recording ? Visibility.Visible : Visibility.Collapsed;
        SendButton.IsEnabled = Composer.IsEnabled && !recording && !string.IsNullOrWhiteSpace(Composer.Text);
        bool direct = SelectedRoomCode is null && IsConnectedChat();
        AttachButton.Visibility = RecordButton.Visibility = direct || recording ? Visibility.Visible : Visibility.Collapsed;
        AttachButton.IsEnabled = direct && !_sendingMedia && !recording;
        RecordButton.IsEnabled = recording || (direct && !_sendingMedia);
    }

    private async void Composer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            await SendComposerAsync();
        }
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendComposerAsync();

    private async Task SendComposerAsync()
    {
        if (!Composer.IsEnabled || _selectedPeerId is not { } peerId || string.IsNullOrWhiteSpace(Composer.Text))
            return;

        string? roomCode = SelectedRoomCode;
        BleRoomNetwork? network = _roomNetwork;
        ActiveLink? attempt = _active;
        var message = new TextMessage(Guid.NewGuid(), Composer.Text, DateTimeOffset.UtcNow);
        if (message.Text.Length > ChatPayloadCodec.MaxTextLength)
        {
            ShowError("Messages can contain up to 2,000 characters.");
            return;
        }

        try
        {
            _store.AddOutgoing(peerId, message);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("The message couldn't be saved. Check access to your ENCRYNX data folder and try again.");
            return;
        }

        HideError();
        Composer.Clear();
        RefreshMessages(scrollToEnd: true);
        var state = DeliveryState.Sent;
        try
        {
            if (roomCode is not null)
            {
                if (network is null || await network.SendRoomMessageAsync(roomCode, message) == 0)
                    throw new IOException("No Bluetooth room link accepted the message.");
            }
            else if (attempt?.Channel is { } channel)
            {
                await channel.SendAsync(ChatPayloadCodec.Encode(message), attempt.Cancellation.Token);
            }
            else
            {
                throw new IOException("The direct chat has disconnected.");
            }
        }
        catch (Exception)
        {
            state = DeliveryState.Failed;
            if (!_closing && roomCode is not null)
            {
                ShowError("The room message couldn't be sent. Check for nearby ENCRYNX devices or try a shorter message.");
            }
            else if (!_closing && attempt is not null && ReferenceEquals(_active, attempt))
            {
                ShowError("The message couldn't be sent. Reconnect and try again.");
                attempt.Stop();
            }
        }

        try
        {
            _store.AdvanceOutgoing(peerId, message.Id, state);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            if (!_closing)
                ShowError("The message's delivery status couldn't be saved.");
        }

        if (!_closing && _selectedPeerId == peerId)
            RefreshMessages();
    }

    private bool IsViewing(string peerId) => !_closing && _selectedPeerId == peerId
        && _atLatest && IsVisible && IsActive && WindowState != WindowState.Minimized;

    private async void Window_Activated(object sender, EventArgs e) => await MarkVisibleChatReadAsync();

    private async Task MarkVisibleChatReadAsync()
    {
        if (_selectedPeerId is not { } peerId || !IsViewing(peerId))
            return;

        await Dispatcher.Yield(DispatcherPriority.Background);
        if (!IsViewing(peerId))
            return;

        if (_notifiedPeerId == peerId)
            HideMessageNotice();
        bool isRoom = SelectedRoomCode is not null;
        try
        {
            if (_store.MarkChatRead(peerId, queueReceipt: !isRoom))
            {
                if (isRoom)
                    RefreshRoomList();
                else
                    RefreshChats();
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("ENCRYNX couldn't save the read status for this chat.");
            return;
        }

        if (isRoom || !IsConnectedChat())
            return;

        ActiveLink attempt = _active!;
        try
        {
            await SendPendingReadReceiptsAsync(attempt);
        }
        catch (Exception)
        {
            if (!_closing && ReferenceEquals(_active, attempt))
            {
                ShowError("The read receipt couldn't be sent. Reconnect to retry.");
                attempt.Stop();
            }
        }
    }

    private async Task SendPendingReadReceiptsAsync(ActiveLink attempt)
    {
        if (attempt.SendingReadReceipts)
            return;

        attempt.SendingReadReceipts = true;
        SecureChannel channel = attempt.Channel!;
        string peerId = channel.Peer.Id;
        try
        {
            while (true)
            {
                Guid[] pending = _store.GetPendingReadReceipts(peerId);
                if (pending.Length == 0)
                    break;

                var sent = new List<Guid>(pending.Length);
                try
                {
                    foreach (Guid id in pending)
                    {
                        await channel.SendAsync(ChatPayloadCodec.Encode(new Receipt(id, DeliveryState.Read)),
                            attempt.Cancellation.Token);
                        sent.Add(id);
                    }
                }
                finally
                {
                    _store.RecordReadReceiptsSent(peerId, sent);
                }
            }
        }
        finally
        {
            attempt.SendingReadReceipts = false;
        }
    }

    private void ShowMessageNotice(string peerId, string name)
    {
        _notifiedPeerId = peerId;
        NoticeText.Text = $"New message · {name}";
        MessageNotice.Visibility = Visibility.Visible;
        OpenNoticeButton.Visibility = Visibility.Visible;
    }

    private void HideMessageNotice()
    {
        _notifiedPeerId = null;
        MessageNotice.Visibility = Visibility.Collapsed;
    }

    private void OpenNotice_Click(object sender, RoutedEventArgs e)
    {
        if (_notifiedPeerId is { } peerId)
            SelectChat(peerId);
    }

    private void Security_Click(object sender, RoutedEventArgs e)
    {
        Contact? contact = _selectedPeerId is not null ? _store.GetContact(_selectedPeerId) : null;
        var dialog = new SecurityWindow(_store.Identity, contact, _securityEvents) { Owner = this };
        if (dialog.ShowDialog() != true || contact is null)
            return;

        try
        {
            _store.MarkVerified(contact.Id);
            LogSecurity($"Fingerprint verified for {contact.Name} ({contact.Id}).");
            UpdateControls();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("ENCRYNX couldn't save the verified contact.");
        }
    }

    private sealed record ChatRow(string Id, string Name, string UnreadLabel)
    {
        public string Initial => Name.Length == 0 ? "?" : Name.StartsWith("Room ", StringComparison.Ordinal)
            ? "#" : char.ToUpperInvariant(Name.TrimStart()[0]).ToString();
        public bool HasUnread => UnreadLabel.EndsWith("unread", StringComparison.Ordinal);
    }

    private sealed record ChatBubble(Guid Id, string Text, string Detail, bool Outgoing, string? MediaKind = null,
        ImageSource? Thumbnail = null, bool Playing = false)
    {
        public bool IsPhoto => MediaKind == MediaTransfer.KindImage;
        public bool IsVoice => MediaKind == MediaTransfer.KindVoice;
        public bool IsText => MediaKind is null;
        public string VoiceGlyph => Playing ? "■" : "▶";
        public string AccessibleText => $"{(Outgoing ? "Sent" : "Received")}. {Text} {Detail}";
    }
}
