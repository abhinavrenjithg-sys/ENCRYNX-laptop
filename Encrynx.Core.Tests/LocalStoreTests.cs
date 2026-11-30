using System.Text;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;

namespace Encrynx.Core.Tests;

public sealed class LocalStoreTests
{
    [Fact]
    public void UpgradesLegacyHistoryAndRecoversAnInterruptedAppend()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, $"history-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            const string room = "ROOM0042";
            string historyPath = Path.Combine(directory, "history.bin");
            var first = new StoredMessage(Guid.NewGuid(), room, MessageDirection.Incoming, "Legacy text",
                DateTimeOffset.UtcNow.AddMinutes(-1), DeliveryState.Delivered);
            ProtectedFile.WriteJson(historyPath, new[] { first });
            string originalId;
            using (var store = LocalStore.Open(directory, "Test laptop"))
            {
                originalId = store.Identity.Id;
                Assert.Equal(first, Assert.Single(store.GetMessages(room)));
                store.SetDisplayId("Desk 42");
                store.JoinRoom("0042");
                Assert.Equal(originalId, store.Identity.Id);
                Assert.True(store.MarkChatRead(room, queueReceipt: false));
                Assert.True(store.TryAddIncoming(room, new TextMessage(Guid.NewGuid(), "New message", DateTimeOffset.UtcNow), "Phone"));
            }
            long committedLength = new FileInfo(historyPath).Length;
            using (var file = new FileStream(historyPath, FileMode.Append))
                file.Write(new byte[] { 0, 0, 1, 0, 255 });

            using var reloaded = LocalStore.Open(directory, "Test laptop");
            Assert.Equal(committedLength, new FileInfo(historyPath).Length);
            Assert.Equal("Desk 42", reloaded.Identity.Name);
            Assert.Equal(originalId, reloaded.Identity.Id);
            Assert.Equal("0042", Assert.Single(reloaded.GetRooms()));
            Assert.Equal(2, reloaded.GetMessageCount(room));
            Assert.Equal(1, reloaded.GetUnreadCount(room));
            Assert.Equal("Phone", Assert.Single(reloaded.GetMessages(room, limit: 1)).SenderName);
            Assert.Equal(DeliveryState.Read, reloaded.GetMessages(room)[0].State);
            Assert.Empty(reloaded.GetPendingReadReceipts(room));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory))
                File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void KeepsTheIdentityContactsAndHistoryProtectedAcrossRestarts()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, $"storage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var remote = DeviceIdentity.Create("Test phone");
            var peer = new PeerIdentity(remote.Id, remote.Name, remote.PublicKey.ToArray());
            var message = new TextMessage(Guid.NewGuid(), "Stored message", DateTimeOffset.UtcNow);
            string localId;
            using (var store = LocalStore.Open(directory, "Test laptop"))
            {
                localId = store.Identity.Id;
                store.RecordPeer(peer);
                store.MarkVerified(peer.Id);
                Assert.True(store.TryAddIncoming(peer.Id, message));
                Assert.False(store.TryAddIncoming(peer.Id, message));
                Assert.True(store.MarkChatRead(peer.Id));
                Assert.False(store.MarkChatRead(peer.Id));
                store.AddOutgoing(peer.Id, message with { Id = Guid.NewGuid() });
                var outgoing = store.GetMessages(peer.Id).Single(row => row.Direction == MessageDirection.Outgoing);
                Assert.True(store.AdvanceOutgoing(peer.Id, outgoing.Id, DeliveryState.Read));
                Assert.False(store.AdvanceOutgoing(peer.Id, outgoing.Id, DeliveryState.Delivered));
                Assert.False(store.AdvanceOutgoing(peer.Id, outgoing.Id, DeliveryState.Failed));
                Assert.Throws<IdentityChangedException>(() => store.CheckKnownIdentity(peer with { PublicKey = [1] }));
            }

            Assert.DoesNotContain(message.Text, Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "history.bin"))));
            Assert.DoesNotContain(peer.Name, Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "contacts.bin"))));

            using var reloaded = LocalStore.Open(directory, "Test laptop");
            Assert.Equal(localId, reloaded.Identity.Id);
            Assert.True(reloaded.GetContact(peer.Id)!.Verified);
            Assert.Equal(2, reloaded.GetMessages(peer.Id).Length);
            Assert.Equal(DeliveryState.Read, reloaded.GetMessages(peer.Id).Single(row => row.Direction == MessageDirection.Outgoing).State);
            Assert.True(reloaded.GetMessages(peer.Id).Single(row => row.Direction == MessageDirection.Incoming).ReadReceiptPending);
            reloaded.RecordReadReceiptSent(peer.Id, message.Id);
            Assert.False(reloaded.GetMessages(peer.Id).Single(row => row.Direction == MessageDirection.Incoming).ReadReceiptPending);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                // These are the files created in this uniquely named test directory.
                foreach (string file in Directory.EnumerateFiles(directory))
                    File.Delete(file);
                Directory.Delete(directory);
            }
        }
    }
}
