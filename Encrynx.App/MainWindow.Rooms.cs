using System.Runtime.InteropServices;
using System.Windows;
using Encrynx.App.Bluetooth;
using Encrynx.Core.Mesh;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;

namespace Encrynx.App;

public partial class MainWindow
{
    private BleRoomNetwork? _roomNetwork;
    private bool _startingRooms;
    private long _retryRoomsAt;
    private string _roomStatus = "Starting Bluetooth LE…";

    private string? SelectedRoomCode => _selectedPeerId is { Length: 8 } id
        && id.StartsWith("ROOM", StringComparison.Ordinal) && RoomCodes.IsValid(id[4..]) ? id[4..] : null;

    private string GetRoomStatus()
    {
        if (_roomNetwork is not { Running: true } network)
            return _roomStatus;
        return network.LinkCount switch
        {
            0 => "Looking for nearby ENCRYNX devices…",
            1 => "Bluetooth LE · 1 mesh link",
            int count => $"Bluetooth LE · {count} mesh links"
        };
    }

    private async Task EnsureRoomsNetworkAsync(bool retry = false)
    {
        if (_closing || _startingRooms || _roomNetwork is { Running: true }
            || (!retry && Environment.TickCount64 < _retryRoomsAt))
            return;
        string[] codes = _store.GetRooms();
        if (codes.Length == 0)
            return;

        _startingRooms = true;
        _roomStatus = "Starting Bluetooth LE…";
        UpdateControls();
        _roomNetwork?.Dispose();
        var network = new BleRoomNetwork(Dispatcher, _store.Identity, id =>
            _store.GetContact(id) is { } contact ? new PeerIdentity(contact.Id, contact.Name, contact.PublicKey) : null);
        _roomNetwork = network;
        network.Changed += RoomsNetworkChanged;
        network.MessageReceived += ReceiveRoomMessage;
        network.SecurityEvent += LogSecurity;
        foreach (string code in codes)
            network.Join(code);

        try
        {
            if (!await network.StartAsync())
                _roomStatus = "Bluetooth LE unavailable";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            network.Dispose();
            _roomStatus = "Bluetooth LE unavailable";
            if (!_closing)
                LogSecurity($"The room network couldn't start ({ex.HResult:X8}).");
        }
        finally
        {
            _startingRooms = false;
            _retryRoomsAt = Environment.TickCount64 + 15_000;
            if (!_closing)
                UpdateControls();
        }
    }

    private void RoomsNetworkChanged()
    {
        if (_closing)
            return;
        if (_roomNetwork is { Running: false } && !_startingRooms)
        {
            _roomStatus = "Bluetooth LE disconnected";
            _retryRoomsAt = Environment.TickCount64 + 5_000;
        }
        UpdateControls();
    }

    private void RefreshRoomList()
    {
        // Refresh both selectors together so programmatic selection never switches mode.
        bool previous = _updatingChats;
        _updatingChats = true;
        try
        {
            RoomRow[] rooms = _store.GetRooms().Select(code =>
            {
                string id = RoomCodes.ConversationId(code);
                int unread = _store.GetUnreadCount(id);
                return new RoomRow(id, $"Room {code}", unread == 0 ? "" : $"{unread} unread");
            }).ToArray();
            RoomsList.ItemsSource = rooms;
            RoomsList.SelectedValue = SelectedRoomCode is null ? null : _selectedPeerId;
            RoomsEmpty.Visibility = rooms.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _updatingChats = previous;
        }
    }

    private async void CreateRoom_Click(object sender, RoutedEventArgs e) => await OpenRoomEntryAsync(EntryKind.CreateRoom);
    private async void JoinRoom_Click(object sender, RoutedEventArgs e) => await OpenRoomEntryAsync(EntryKind.JoinRoom);

    private async Task OpenRoomEntryAsync(EntryKind kind)
    {
        var dialog = new EntryWindow(kind) { Owner = this };
        if (dialog.ShowDialog() != true || _closing)
            return;
        await JoinRoomCodeAsync(dialog.Value);
    }

    private async Task JoinRoomCodeAsync(string code)
    {
        try
        {
            _store.JoinRoom(code);
            _roomNetwork?.Join(code);
            HideError();
            RefreshRoomList();
            SelectChat(RoomCodes.ConversationId(code));
            await EnsureRoomsNetworkAsync(retry: true);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("The room couldn't be saved on this PC.");
        }
    }

    private void LeaveRoom_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRoomCode is not { } code)
            return;
        try
        {
            _store.LeaveRoom(code);
            _roomNetwork?.Leave(code);
            if (_store.GetRooms().Length == 0)
            {
                _roomNetwork?.Dispose();
                _roomNetwork = null;
            }
            SelectChat(null);
            RefreshRoomList();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("The room membership couldn't be updated.");
        }
    }

    private async void CopyRoom_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRoomCode is not { } code)
            return;
        await ShowInviteAsync(new InviteWindow($"Room {code}",
            "Scan this QR with ENCRYNX on a phone, or share the link. Anyone with the code can read the room.",
            InviteLinks.RoomAppLink(code), InviteLinks.RoomWebLink(code), InviteLinks.RoomShareText(code)));
    }

    private async void Invite_Click(object sender, RoutedEventArgs e) =>
        await ShowInviteAsync(new InviteWindow("Invite & QR",
            "On the phone: ENCRYNX → Connect with QR code → Scan, or paste this link. Then pair over Bluetooth and Connect.",
            InviteLinks.Card(_store.Identity), InviteLinks.WebLink(_store.Identity), InviteLinks.ShareText(_store.Identity)));

    private async Task ShowInviteAsync(InviteWindow dialog)
    {
        dialog.Owner = this;
        if (dialog.ShowDialog() != true || _closing)
            return;
        if (dialog.RoomCode is { } code)
        {
            await JoinRoomCodeAsync(code);
            return;
        }
        if (dialog.Peer is not { } peer)
            return;
        if (peer.Id == _store.Identity.Id)
        {
            ShowError("That is this PC's own invite.");
            return;
        }
        try
        {
            Contact contact = _store.RecordPeer(peer);
            LogSecurity($"Invite link added {contact.Name} ({contact.Id}). Not verified until fingerprints are compared.");
            RefreshChats();
            SelectChat(contact.Id);
            ShowToast($"Added {contact.Name}. Pair it in Bluetooth settings, then Connect.");
        }
        catch (IdentityChangedException ex)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("The contact couldn't be saved.");
        }
    }

    private async void EditDisplayId_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new EntryWindow(EntryKind.DisplayId, _store.Identity.Name) { Owner = this };
        if (dialog.ShowDialog() != true || _closing)
            return;
        try
        {
            _store.SetDisplayId(dialog.Value);
            PcName.Text = _store.Identity.Name;
            if (_roomNetwork is { Running: true } network)
                await network.AnnounceAsync();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("Your display ID couldn't be saved.");
        }
    }

    private void ReceiveRoomMessage(RoomMessage room)
    {
        if (_closing)
            return;
        string conversation = RoomCodes.ConversationId(room.Code);
        try
        {
            if (!_store.TryAddIncoming(conversation, room.Message, room.SenderName))
                return;
            RefreshRoomList();
            if (_selectedPeerId == conversation)
                RefreshMessages(scrollToEnd: _atLatest);
            if (!IsViewing(conversation))
                NotifyIncoming(conversation, $"Room {room.Code}", room.Message.Text);
            _ = MarkVisibleChatReadAsync();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            ShowError("The incoming room message couldn't be saved on this PC.");
        }
    }

    private sealed record RoomRow(string Id, string Name, string UnreadLabel)
    {
        public string Initial => "#";
        public bool HasUnread => UnreadLabel.EndsWith("unread", StringComparison.Ordinal);
    }
}
