using System.Buffers.Binary;

namespace Encrynx.Core.Storage;

// The v1 history was a single DPAPI-protected JSON list. V2 keeps DPAPI protection
// on each committed batch and compacts periodically, so status updates stay small.
internal sealed class HistoryJournal(string path)
{
    private static ReadOnlySpan<byte> Magic => "ENCRYNX2"u8;
    private long _committedLength;
    private int _batches;

    public StoredMessage[] Read()
    {
        if (!File.Exists(path))
            return [];

        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        Span<byte> magic = stackalloc byte[Magic.Length];
        if (file.ReadAtLeast(magic, magic.Length, false) != magic.Length || !magic.SequenceEqual(Magic))
        {
            file.Dispose();
            return ProtectedFile.ReadJson<StoredMessage[]>(path);
        }

        var messages = new Dictionary<Guid, StoredMessage>();
        Span<byte> header = stackalloc byte[sizeof(int)];
        _committedLength = file.Position;
        while (file.Position < file.Length)
        {
            if (file.ReadAtLeast(header, header.Length, false) != header.Length)
                break;
            int length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length <= 0)
                throw new InvalidDataException("Invalid protected history record length.");
            if (file.Length - file.Position < length)
                break;

            var encrypted = new byte[length];
            file.ReadExactly(encrypted);
            foreach (StoredMessage message in ProtectedFile.DecryptJson<StoredMessage[]>(encrypted))
                messages[message.Id] = message;
            _committedLength = file.Position;
            _batches++;
        }

        if (_batches == 0)
            throw new InvalidDataException("The protected history is missing its initial record.");
        if (_committedLength != file.Length)
        {
            // A crash can leave an incomplete final append. Complete records still authenticate.
            file.SetLength(_committedLength);
            file.Flush(flushToDisk: true);
        }
        return messages.Values.ToArray();
    }

    /// <summary>Replaces the whole history, for deletions (an append can only add or update).</summary>
    public void Rewrite(StoredMessage[] snapshot) => WriteSnapshot(snapshot);

    public void Commit(StoredMessage[] changes, IReadOnlyDictionary<Guid, StoredMessage> messages)
    {
        if (_committedLength == 0 || _batches >= Math.Clamp(messages.Count / 2, 128, 512))
        {
            var updated = changes.Select(message => message.Id).ToHashSet();
            WriteSnapshot(messages.Values.Where(message => !updated.Contains(message.Id)).Concat(changes).ToArray());
            return;
        }
        Append(changes);
    }

    private void WriteSnapshot(StoredMessage[] snapshot)
    {
        {
            byte[] encrypted = ProtectedFile.EncryptJson(snapshot);
            long length = 0;
            ProtectedFile.WriteAtomically(path, file =>
            {
                file.Write(Magic);
                WriteRecord(file, encrypted);
                length = file.Position;
            });
            _committedLength = length;
            _batches = 1;
        }
    }

    private void Append(StoredMessage[] changes)
    {
        byte[] record = ProtectedFile.EncryptJson(changes);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        if (stream.Length < _committedLength)
            throw new InvalidDataException("Protected history changed while ENCRYNX was open.");
        stream.Position = _committedLength;
        try
        {
            WriteRecord(stream, record);
            stream.SetLength(stream.Position);
            stream.Flush(flushToDisk: true);
            _committedLength = stream.Position;
            _batches++;
        }
        catch
        {
            stream.SetLength(_committedLength);
            stream.Flush(flushToDisk: true);
            throw;
        }
    }

    private static void WriteRecord(Stream file, byte[] encrypted)
    {
        Span<byte> header = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, encrypted.Length);
        file.Write(header);
        file.Write(encrypted);
    }
}
