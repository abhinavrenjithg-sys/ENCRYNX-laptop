using System.Security.Cryptography;
using Encrynx.Core.Mesh;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Storage;

public enum MessageDirection
{
    Incoming,
    Outgoing
}

public sealed record Contact(
    string Id, string Name, byte[] PublicKey, bool Verified, DateTimeOffset LastSeen);

public sealed record StoredMessage(
    Guid Id, string PeerId, MessageDirection Direction, string Text, DateTimeOffset Timestamp, DeliveryState State,
    bool ReadReceiptPending = false, string? SenderName = null, string? MediaKind = null, long MediaDurationMs = 0);

public sealed class IdentityChangedException(string peerId)
    : Exception($"The identity key for known device {peerId} has changed. Possible impersonation.");

public sealed class LocalStore : IDisposable
{
    private readonly object _gate = new();
    private readonly string _contactsPath;
    private readonly string _preferencesPath;
    private readonly string _mediaDirectory;
    private readonly HistoryJournal _journal;
    private readonly Dictionary<Guid, StoredMessage> _messages = [];
    private readonly Dictionary<string, Conversation> _conversations = new(StringComparer.Ordinal);
    private List<Contact> _contacts;
    private Preferences _preferences;

    private LocalStore(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        _contactsPath = Path.Combine(directory, "contacts.bin");
        _preferencesPath = Path.Combine(directory, "preferences.bin");
        _mediaDirectory = Path.Combine(directory, "media");
        _journal = new HistoryJournal(Path.Combine(directory, "history.bin"));

        _contacts = File.Exists(_contactsPath) ? ProtectedFile.ReadJson<List<Contact>>(_contactsPath) : [];
        _preferences = File.Exists(_preferencesPath) ? ProtectedFile.ReadJson<Preferences>(_preferencesPath) : new(null, []);
        foreach (StoredMessage message in _journal.Read())
            Index(message);

        // An interrupted send cannot complete after the process has restarted.
        SaveMessages(_messages.Values.Where(message => message.State == DeliveryState.Pending)
            .Select(message => message with { State = DeliveryState.Failed }).ToArray());
        Identity = OpenIdentity(Path.Combine(directory, "identity.bin"), _preferences.DisplayId ?? name);
    }

    public DeviceIdentity Identity { get; }

    public static LocalStore Open()
    {
        string directory = Environment.GetEnvironmentVariable("LOCALAPPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new LocalStore(Path.Combine(directory, "ENCRYNX"), Environment.MachineName);
    }

    internal static LocalStore Open(string directory, string name) => new(directory, name);

    public Contact[] GetContacts()
    {
        lock (_gate)
            return _contacts.OrderByDescending(contact => contact.LastSeen).ToArray();
    }

    public Contact? GetContact(string peerId)
    {
        lock (_gate)
            return _contacts.Find(contact => contact.Id == peerId);
    }

    public StoredMessage[] GetMessages(string peerId, int limit = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        lock (_gate)
        {
            if (!_conversations.TryGetValue(peerId, out Conversation? conversation))
                return [];
            var rows = conversation.Messages.Values;
            int count = Math.Min(limit, rows.Count);
            var result = new StoredMessage[count];
            for (int i = 0; i < count; i++)
                result[i] = rows[rows.Count - count + i];
            return result;
        }
    }

    public int GetMessageCount(string peerId)
    {
        lock (_gate)
            return _conversations.TryGetValue(peerId, out Conversation? conversation) ? conversation.Messages.Count : 0;
    }

    public int GetUnreadCount(string peerId)
    {
        lock (_gate)
            return _conversations.TryGetValue(peerId, out Conversation? conversation) ? conversation.Unread.Count : 0;
    }

    public Guid[] GetPendingReadReceipts(string peerId)
    {
        lock (_gate)
            return _conversations.TryGetValue(peerId, out Conversation? conversation) ? conversation.PendingReceipts.ToArray() : [];
    }

    public void SetDisplayId(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
            throw new ArgumentException("Use 1 to 64 printable characters for your display ID.", nameof(name));
        lock (_gate)
        {
            SavePreferences(_preferences with { DisplayId = name });
            Identity.Name = name;
        }
    }

    public string[] GetRooms()
    {
        lock (_gate)
            return _preferences.Rooms.ToArray();
    }

    public void JoinRoom(string code)
    {
        if (!RoomCodes.IsValid(code))
            throw new ArgumentException("Use a four-digit room code.", nameof(code));
        lock (_gate)
        {
            if (!_preferences.Rooms.Contains(code))
                SavePreferences(_preferences with { Rooms = [.. _preferences.Rooms, code] });
        }
    }

    public void LeaveRoom(string code)
    {
        lock (_gate)
        {
            if (_preferences.Rooms.Contains(code))
                SavePreferences(_preferences with { Rooms = _preferences.Rooms.Where(room => room != code).ToArray() });
        }
    }

    public void CheckKnownIdentity(PeerIdentity peer)
    {
        lock (_gate)
            CheckKey(_contacts.Find(contact => contact.Id == peer.Id), peer);
    }

    public Contact RecordPeer(PeerIdentity peer)
    {
        lock (_gate)
        {
            int index = _contacts.FindIndex(contact => contact.Id == peer.Id);
            Contact? previous = index < 0 ? null : _contacts[index];
            CheckKey(previous, peer);

            var contact = new Contact(peer.Id, peer.Name, peer.PublicKey, previous?.Verified ?? false, DateTimeOffset.UtcNow);
            var contacts = new List<Contact>(_contacts);
            if (index < 0)
                contacts.Add(contact);
            else
                contacts[index] = contact;

            SaveContacts(contacts);
            return contact;
        }
    }

    public void MarkVerified(string peerId)
    {
        lock (_gate)
        {
            int index = _contacts.FindIndex(contact => contact.Id == peerId);
            if (index < 0 || _contacts[index].Verified)
                return;

            var contacts = new List<Contact>(_contacts);
            contacts[index] = contacts[index] with { Verified = true };
            SaveContacts(contacts);
        }
    }

    public void AddOutgoing(string peerId, TextMessage message, string? mediaKind = null, long mediaDurationMs = 0)
    {
        lock (_gate)
        {
            var stored = new StoredMessage(message.Id, peerId, MessageDirection.Outgoing, message.Text,
                message.Timestamp, DeliveryState.Pending, MediaKind: mediaKind, MediaDurationMs: mediaDurationMs);
            SaveMessages([stored]);
        }
    }

    public bool TryAddIncoming(string peerId, TextMessage message, string? senderName = null,
        string? mediaKind = null, long mediaDurationMs = 0)
    {
        lock (_gate)
        {
            if (_messages.ContainsKey(message.Id))
                return false;

            var stored = new StoredMessage(message.Id, peerId, MessageDirection.Incoming, message.Text,
                message.Timestamp, DeliveryState.Delivered, SenderName: senderName,
                MediaKind: mediaKind, MediaDurationMs: mediaDurationMs);
            SaveMessages([stored]);
            return true;
        }
    }

    /// <summary>Deletes one message (and its photo or voice note) from this PC only.</summary>
    public bool DeleteMessage(string peerId, Guid id)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(id, out StoredMessage? message) || message.PeerId != peerId)
                return false;
            RemoveAndRewrite([message]);
            return true;
        }
    }

    /// <summary>Deletes a whole conversation's history from this PC only. The contact stays.</summary>
    public int DeleteConversation(string peerId)
    {
        lock (_gate)
        {
            if (!_conversations.TryGetValue(peerId, out Conversation? conversation))
                return 0;
            StoredMessage[] removed = conversation.Messages.Values.ToArray();
            RemoveAndRewrite(removed);
            return removed.Length;
        }
    }

    private void RemoveAndRewrite(StoredMessage[] removed)
    {
        var ids = removed.Select(message => message.Id).ToHashSet();
        _journal.Rewrite(_messages.Values.Where(message => !ids.Contains(message.Id)).ToArray());
        foreach (StoredMessage message in removed)
        {
            _messages.Remove(message.Id);
            if (_conversations.TryGetValue(message.PeerId, out Conversation? conversation))
            {
                conversation.Messages.Remove((message.Timestamp, message.Id));
                conversation.Unread.Remove(message.Id);
                conversation.PendingReceipts.Remove(message.Id);
                if (conversation.Messages.Count == 0)
                    _conversations.Remove(message.PeerId);
            }
            if (message.MediaKind is not null)
                DeleteMedia(message.Id);
        }
    }

    public bool HasMessage(Guid id)
    {
        lock (_gate)
            return _messages.ContainsKey(id);
    }

    /// <summary>Saves a photo or voice note, encrypted for this Windows user.</summary>
    public void SaveMedia(Guid id, byte[] data)
    {
        Directory.CreateDirectory(_mediaDirectory);
        ProtectedFile.Write(MediaPath(id), data);
    }

    public byte[]? ReadMedia(Guid id)
    {
        string path = MediaPath(id);
        return File.Exists(path) ? ProtectedFile.Read(path) : null;
    }

    public void DeleteMedia(Guid id)
    {
        try { File.Delete(MediaPath(id)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string MediaPath(Guid id) => Path.Combine(_mediaDirectory, $"{id:N}.bin");

    public bool AdvanceOutgoing(string peerId, Guid id, DeliveryState state)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(id, out StoredMessage? message) || message.PeerId != peerId
                || message.Direction != MessageDirection.Outgoing)
                return false;

            DeliveryState current = message.State;
            if (state == DeliveryState.Failed ? current != DeliveryState.Pending : current >= state)
                return false;

            SaveMessages([message with { State = state }]);
            return true;
        }
    }

    public bool MarkChatRead(string peerId, bool queueReceipt = true)
    {
        lock (_gate)
        {
            if (!_conversations.TryGetValue(peerId, out Conversation? conversation) || conversation.Unread.Count == 0)
                return false;

            SaveMessages(conversation.Unread.Select(id =>
                _messages[id] with { State = DeliveryState.Read, ReadReceiptPending = queueReceipt }).ToArray());
            return true;
        }
    }

    public void RecordReadReceiptSent(string peerId, Guid id) => RecordReadReceiptsSent(peerId, [id]);

    public void RecordReadReceiptsSent(string peerId, IReadOnlyCollection<Guid> ids)
    {
        lock (_gate)
        {
            StoredMessage[] changes = ids.Select(id => _messages.GetValueOrDefault(id))
                .OfType<StoredMessage>().Where(message => message.PeerId == peerId && message.ReadReceiptPending)
                .Select(message => message with { ReadReceiptPending = false }).ToArray();
            SaveMessages(changes);
        }
    }

    private static void CheckKey(Contact? contact, PeerIdentity peer)
    {
        if (contact is not null && !contact.PublicKey.AsSpan().SequenceEqual(peer.PublicKey))
            throw new IdentityChangedException(peer.Id);
    }

    private void Index(StoredMessage message)
    {
        if (!_conversations.TryGetValue(message.PeerId, out Conversation? conversation))
        {
            conversation = new Conversation();
            _conversations.Add(message.PeerId, conversation);
        }
        _messages[message.Id] = message;
        conversation.Messages[(message.Timestamp, message.Id)] = message;
        if (message.Direction == MessageDirection.Incoming && message.State == DeliveryState.Delivered)
            conversation.Unread.Add(message.Id);
        else
            conversation.Unread.Remove(message.Id);
        if (message.ReadReceiptPending)
            conversation.PendingReceipts.Add(message.Id);
        else
            conversation.PendingReceipts.Remove(message.Id);
    }

    private void SaveContacts(List<Contact> contacts)
    {
        ProtectedFile.WriteJson(_contactsPath, contacts);
        _contacts = contacts;
    }

    private void SaveMessages(StoredMessage[] changes)
    {
        if (changes.Length == 0)
            return;
        _journal.Commit(changes, _messages);
        foreach (StoredMessage change in changes)
            Index(change);
    }

    private void SavePreferences(Preferences preferences)
    {
        ProtectedFile.WriteJson(_preferencesPath, preferences);
        _preferences = preferences;
    }

    private static DeviceIdentity OpenIdentity(string path, string name)
    {
        if (File.Exists(path))
        {
            byte[] privateKey = ProtectedFile.Read(path);
            try
            {
                return DeviceIdentity.Import(privateKey, name);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }
        }

        var identity = DeviceIdentity.Create(name);
        try
        {
            byte[] privateKey = identity.ExportPrivateKey();
            try
            {
                ProtectedFile.Write(path, privateKey, overwrite: false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }
            return identity;
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    public void Dispose() => Identity.Dispose();

    private sealed record Preferences(string? DisplayId, string[] Rooms);

    private sealed class Conversation
    {
        public SortedList<(DateTimeOffset Time, Guid Id), StoredMessage> Messages { get; } = [];
        public HashSet<Guid> Unread { get; } = [];
        public HashSet<Guid> PendingReceipts { get; } = [];
    }
}
