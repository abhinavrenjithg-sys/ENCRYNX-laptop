# ENCRYNX for Windows — build specification

Build a Windows desktop app that chats with the ENCRYNX Android app **and** with other copies of
itself (laptop ↔ phone, laptop ↔ laptop) over **Bluetooth Classic RFCOMM**, using exactly the
same protocol and cryptography as the Android app's "direct mode". No internet, no servers.

`test-vectors.json` (next to this file) holds known-good values produced by the Android app's own
code. **The crypto layer must reproduce every value in it before any Bluetooth work is trusted.**

---

## 1. Tech stack (required)

- C# / **.NET 8**, **WPF**, single solution `EncrynxWindows.sln` in this folder.
- Target framework `net8.0-windows10.0.19041.0` so the WinRT Bluetooth APIs are available:
  `Windows.Devices.Bluetooth`, `Windows.Devices.Bluetooth.Rfcomm`, `Windows.Devices.Enumeration`,
  `Windows.Networking.Sockets.StreamSocket` / `StreamSocketListener`.
- Crypto: only `System.Security.Cryptography` (ECDsa, ECDiffieHellman, AesGcm, HMACSHA256,
  SHA256, ProtectedData). No third-party crypto.
- JSON: `System.Text.Json`.
- Projects:
  - `Encrynx.Core` (class library, no UI): crypto, framing, protocol, storage.
  - `Encrynx.App` (WPF app).
  - `Encrynx.Core.Tests` (xUnit): test-vector tests + round-trip tests.
- Final output: a self-contained single-file `ENCRYNX.exe`
  (`dotnet publish Encrynx.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`)
  copied to `dist\ENCRYNX.exe` in this folder.

## 2. Transport

- RFCOMM service UUID: **`7f3c2a10-5b8e-4c1d-9a6f-e3b2c1d0a9f8`**, service name `ENCRYNX`.
- **Server (listen):** `RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(uuid))`,
  bind a `StreamSocketListener` to `provider.ServiceId.AsString()` with
  `SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication`, then
  `provider.StartAdvertising(listener)`. Add an SDP Service Name attribute (0x100) = "ENCRYNX".
  The Android app connects with `createRfcommSocketToServiceRecord(uuid)` (a *secure* socket),
  so the two devices must be **paired** in Windows Bluetooth settings first.
- **Client (connect):** list paired devices with
  `DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true))`;
  for the chosen device get `BluetoothDevice.FromIdAsync`, then
  `GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(uuid), BluetoothCacheMode.Uncached)`, and
  connect a `StreamSocket` to the service's `ConnectionHostName` / `ConnectionServiceName`.
  Also offer an "Unpaired nearby devices" list (pairing state false) with a **Pair** button
  (`DeviceInformation.Pairing.PairAsync()`).
- The app listens all the time and either side may connect (same as Android).
- One active connection at a time is enough for v1.

## 3. Framing

Every frame on the stream = **4-byte big-endian signed int length** + that many bytes of
**UTF-8 JSON**. Length must be 1 … 65536 (64 KB); anything else is a protocol error → close.
(.NET is little-endian: use `BinaryPrimitives.WriteInt32BigEndian` / `ReadInt32BigEndian`.)

## 4. Identity

- Each install has a long-term **EC P-256** identity key pair (`ECDsa.Create(ECCurve.NamedCurves.nistP256)`).
- Store the private key with **DPAPI** (`ProtectedData.Protect`, `DataProtectionScope.CurrentUser`)
  in `%LOCALAPPDATA%\ENCRYNX\identity.bin`. Never log or display it.
- Public key encoding everywhere = **X.509 SubjectPublicKeyInfo DER** (`ExportSubjectPublicKeyInfo()`,
  `ImportSubjectPublicKeyInfo()`).
- **Device ID** = first 16 hex chars, upper-case, of SHA-256(SPKI).
- **Fingerprint** = first 40 hex chars, upper-case, of SHA-256(SPKI), in groups of 4 separated by
  spaces, with a newline after the 5th group (see `fingerprintA` in the vectors).
- Device name = Windows computer name (e.g. `Environment.MachineName`), max 64 chars.

## 5. Helper: framed SHA-256

`sha256Framed(parts…)` = SHA-256 over the concatenation of, for each part:
4-byte **big-endian** length followed by the bytes (a null part is length −1 with no bytes).

## 6. Handshake (first frame each way, plain JSON)

Each side generates a fresh **ephemeral** P-256 key pair per connection
(`ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256)`) and immediately sends:

```json
{"t":"HELLO","v":1,"id":"<deviceId>","name":"<name>","ik":"<b64 identity SPKI>","ek":"<b64 ephemeral SPKI>","sig":"<b64 signature>"}
```

- `sig` = ECDSA-SHA256 signature by the identity key over
  `helloPayload = sha256Framed(UTF8("ENCRYNX-HELLO-v1"), UTF8(deviceId), ephemeralSpki)`.
  **The signature must be DER-encoded**: `SignData(data, HashAlgorithmName.SHA256,
  DSASignatureFormat.Rfc3279DerSequence)`, and verify with the same format.
  (Java signs the 32-byte helloPayload *as data*, i.e. it is hashed again with SHA-256.)
- Base64 is standard Base64 **with padding** everywhere.
- On receiving the peer's HELLO, reject (log + close) unless: `t=="HELLO"`, `v==1`,
  `id == deviceIdFor(ik)`, `id != my id`, `ek != my ephemeral`, and the signature verifies.

## 7. Session keys

- `shared` = **raw** ECDH secret (32-byte x-coordinate). In .NET use
  `ecdh.DeriveRawSecretAgreement(peerPublicKey)` (.NET 8). **Do not** use `DeriveKeyMaterial`
  (it hashes the secret and will not match Android).
- Order the two devices by ordinal string comparison of their IDs: `low` < `high`.
- `salt = sha256Framed(lowEphemeralSpki, highEphemeralSpki)`
- `prk = HMAC-SHA256(key: salt, data: shared)`
- `keyLowToHigh = HMAC-SHA256(key: prk, data: UTF8("ENCRYNX v1 msg " + low + ">" + high) || 0x01)`
- `keyHighToLow = HMAC-SHA256(key: prk, data: UTF8("ENCRYNX v1 msg " + high + ">" + low) || 0x01)`
- My send key is `keyLowToHigh` if I am `low`, otherwise `keyHighToLow`; the receive key is the other.

## 8. Encrypted frames

After the handshake every frame is:

```json
{"t":"SEC","seq":<long>,"n":"<b64 12-byte nonce>","c":"<b64 ciphertext||16-byte tag>"}
```

- **Seal:** `seq = ++sendSeq` (starts at 1); random 12-byte nonce; AES-256-GCM with 16-byte tag;
  AAD = `UTF8("ENCRYNX|v1|" + senderId + "|" + receiverId + "|" + seq)`; `c` = ciphertext followed
  by the tag (Java's layout — with .NET `AesGcm` concatenate the two).
- **Open:** reject if `seq <= lastReceivedSeq` (replay); nonce must be 12 bytes; decrypt with AAD
  built as `senderId=peer, receiverId=me`; **only after successful decryption** set
  `lastReceivedSeq = seq`. Tampered or replayed frames are dropped and logged, never shown.
- All writes go through **one** writer (a single-threaded queue/`SemaphoreSlim`) so sequence
  numbers hit the wire in order.

## 9. Messages inside SEC (decrypted JSON)

- Text: `{"type":"MSG","id":"<uuid>","text":"<≤2000 chars>","ts":"yyyy-MM-ddTHH:mm:ss.fffZ"}` (UTC).
- Receipt: `{"type":"ACK","id":"<message uuid>","state":"DELIVERED"|"READ"}`.
  Send `DELIVERED` as soon as a MSG is saved; send `READ` when it is shown in an open chat window.
  States only move forward: PENDING → SENT → DELIVERED → READ (FAILED if sending fails).
- Ignore a MSG whose id was already stored (duplicate).
- **Stretch goal (do last, only if everything else works):** photos sent by the Android Phase 1
  app arrive as `{"type":"MEDIA_START","id","kind":"IMAGE"|"VOICE","mime":"image/jpeg"|"audio/mp4","size","chunks","sha":"<b64 sha256 of file>","ts","dur"}`
  followed by `{"type":"MEDIA_CHUNK","id","i":<index>,"d":"<b64 chunk>"}` frames (24 KB chunks,
  max 1 MB). Reassemble, check size and SHA-256, show the image / play the audio, then ACK
  DELIVERED. Also allow sending a JPEG the same way.

## 10. Storage

- `%LOCALAPPDATA%\ENCRYNX\`: identity, contacts (device id, name, identity SPKI, verified flag,
  last seen) and message history (id, peer, direction, text, ts, state).
- Encrypt the history and contacts files with DPAPI (CurrentUser). Plain JSON inside is fine.
- If a known device ID ever presents a **different identity key**, refuse the connection and warn
  the user (possible impersonation).

## 11. User interface (WPF, light, clean)

Colours from the phone app: navy `#0B2545`, teal accent `#13A89E`, background `#F7F7F5`,
text `#13213A`, Segoe UI Variable / Inter. Rounded cards, plenty of white space.

- **Left panel:** "This PC" card (name, device ID, fingerprint, Bluetooth on/off, *Listening…*
  status), **Paired devices** list with *Connect* buttons, **Nearby (not paired)** with *Pair*,
  and **Chats** (previous conversations).
- **Right panel — chat:** header with peer name, connection state
  (`Not connected / Connecting / Handshaking / Secure · AES-256-GCM`) and a *Verified ✓* badge;
  message bubbles (mine right / theirs left) with time and delivery state; input box + Send
  (Enter sends, Shift+Enter new line); *Disconnect* button.
- **Security dialog:** both fingerprints side by side, "I compared them — mark verified" button,
  and a short log of security events (handshake OK/rejected, integrity failure, replay).
- Clear error messages for: Bluetooth off, device not paired, ENCRYNX not open on the other side,
  handshake failed.
- Windows toast or in-app notification when a message arrives in a chat that is not open.

## 12. Tests (must pass)

`Encrynx.Core.Tests` must include:
1. Every value in `test-vectors.json`: device ID, fingerprint, helloPayload, verifying
   `helloSignatureA_der`, ECDH shared secret (import the fixed private scalars), salt, prk, both
   direction keys, and decrypting `frame1_from_A_to_B` with B's receive key to get `inner_json`.
2. Seal/open round trip between two in-memory sessions; tampered ciphertext rejected; replayed and
   reordered frames rejected; a forged frame with a huge seq does not block later real frames.
3. Framing: big-endian length, rejects 0 and > 65536.
4. A full handshake between two in-memory peers over a pipe/`MemoryStream` pair.

Run `dotnet test` and make sure all pass before building the exe.

## 13. Deliverables

- Source in this folder, `README.md` with build + use steps (pair in Windows Settings → open
  ENCRYNX on both devices → Connect), and `dist\ENCRYNX.exe`.
- Do **not** touch anything outside this folder. Do **not** push to GitHub.
