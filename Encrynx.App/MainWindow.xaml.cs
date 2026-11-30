using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Encrynx.App.Bluetooth;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace Encrynx.App;

public partial class MainWindow : Window
{
    private readonly LocalStore _store;
    private readonly RfcommListener _listener;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _radioTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly ObservableCollection<string> _securityEvents = ["No security events yet."];
    private ActiveLink? _active;
    private LinkPhase _phase;
    private bool? _bluetoothOn;
    private bool _checkingRadio;
    private bool _scanning;
    private bool _pairing;
    private bool _listenerError;
    private bool _closing;
    private bool _canClose;

    internal MainWindow(LocalStore store)
    {
        _store = store;
        _listener = new RfcommListener(AcceptIncoming);
        InitializeComponent();
        InitializeMedia();
        PcName.Text = store.Identity.Name;
        PcId.Text = $"Device ID  {store.Identity.Id}";
        PcFingerprint.Text = store.Identity.Fingerprint;
        MessageList.ItemsSource = _bubbles;
        _radioTimer.Tick += async (_, _) => await Task.WhenAll(CheckBluetoothAsync(), EnsureRoomsNetworkAsync());
        RefreshChats();
        RefreshRoomList();
        UpdateControls();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _radioTimer.Start();
        await Task.WhenAll(CheckBluetoothAsync(scan: true), EnsureRoomsNetworkAsync());
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await Task.WhenAll(CheckBluetoothAsync(scan: true), EnsureRoomsNetworkAsync(retry: true));

    private void BluetoothSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            ShowError("Open Bluetooth settings from the Windows Start menu.");
        }
    }

    private async Task CheckBluetoothAsync(bool scan = false)
    {
        if (_checkingRadio || _closing)
            return;

        _checkingRadio = true;
        bool turnedOn = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            bool on = await RfcommTransport.IsBluetoothOnAsync(deadline.Token);
            if (_closing)
                return;

            bool? previous = _bluetoothOn;
            bool changed = previous != on;
            turnedOn = on && changed;
            _bluetoothOn = on;
            if (on)
            {
                await _listener.StartAsync(deadline.Token);
                if (_listenerError || changed)
                    HideError();
                _listenerError = false;
            }
            else
            {
                _listener.Stop();
                _active?.Stop();
                if (changed)
                {
                    SetDevices([], paired: true);
                    SetDevices([], paired: false);
                }
                if (previous == true || (scan && previous == false))
                    ShowError("Bluetooth is off or unavailable. Turn it on in Windows Bluetooth settings.");
            }
        }
        catch (Exception) when (_closing)
        {
        }
        catch (Exception ex)
        {
            if (!_listenerError)
            {
                _listenerError = true;
                LogSecurity($"Bluetooth listener unavailable ({ex.HResult:X8}).");
                ShowError("ENCRYNX couldn't start its Bluetooth listener. Check Windows Bluetooth settings and refresh.");
            }
        }
        finally
        {
            _checkingRadio = false;
            if (!_closing)
                UpdateControls();
        }

        if (_bluetoothOn == true && (scan || turnedOn))
            await ScanDevicesAsync();
    }

    private async Task ScanDevicesAsync()
    {
        if (_scanning || _closing || _bluetoothOn != true)
            return;

        _scanning = true;
        UpdateControls();
        if (PairedDevices.Items.Count == 0)
            PairedEmpty.Text = "Checking paired devices…";
        if (NearbyDevices.Items.Count == 0)
            NearbyEmpty.Text = "Searching for nearby devices…";

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            SetDevices(await RfcommTransport.FindDevicesAsync(paired: true, deadline.Token), paired: true);
            SetDevices(await RfcommTransport.FindDevicesAsync(paired: false, deadline.Token), paired: false);
        }
        catch (Exception) when (_closing || _bluetoothOn != true)
        {
        }
        catch (Exception)
        {
            if (PairedDevices.Items.Count == 0)
                PairedEmpty.Text = "Select Refresh to check paired devices.";
            if (NearbyDevices.Items.Count == 0)
                NearbyEmpty.Text = "Select Refresh to search again.";
            ShowError("Windows couldn't finish scanning for Bluetooth devices. Select Refresh to retry.");
        }
        finally
        {
            _scanning = false;
            if (!_closing)
                UpdateControls();
        }
    }

    private void SetDevices(BluetoothDeviceRow[] devices, bool paired)
    {
        if (_closing)
            return;

        ItemsControl list = paired ? PairedDevices : NearbyDevices;
        TextBlock empty = paired ? PairedEmpty : NearbyEmpty;
        if (_bluetoothOn != true)
            devices = [];

        list.ItemsSource = devices;
        empty.Visibility = devices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = _bluetoothOn != true ? "Turn on Bluetooth to see devices." : paired
            ? "No paired devices. Pair a phone or PC in Windows Settings."
            : "No nearby devices found. Make the other device discoverable and refresh.";
    }

    private async void Pair_Click(object sender, RoutedEventArgs e)
    {
        if (_pairing || _scanning || _closing || _active is not null ||
            (sender as Button)?.CommandParameter is not BluetoothDeviceRow row)
            return;
        if (_bluetoothOn != true)
        {
            ShowError("Bluetooth is off. Turn it on in Windows Settings first.");
            return;
        }

        _pairing = true;
        HideError();
        UpdateControls();
        try
        {
            DevicePairingResult result = await row.Device.Pairing.PairAsync().AsTask(_lifetime.Token);
            if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                await ScanDevicesAsync();
            else if (!_closing)
                ShowError($"Pairing didn't finish ({result.Status}). Try again in Windows Bluetooth settings.");
        }
        catch (Exception) when (_closing)
        {
        }
        catch (Exception)
        {
            ShowError("Windows couldn't pair this device. Try pairing in Windows Bluetooth settings.");
        }
        finally
        {
            _pairing = false;
            if (!_closing)
                UpdateControls();
        }
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _active is not null || (sender as Button)?.CommandParameter is not BluetoothDeviceRow row)
            return;
        if (_bluetoothOn != true)
        {
            ShowError("Bluetooth is off. Turn it on in Windows Settings first.");
            return;
        }
        if (!row.Device.Pairing.IsPaired)
        {
            ShowError("This device isn't paired. Pair it in Windows Bluetooth settings first.");
            return;
        }

        BeginConnection(row.Name, row, incoming: null);
    }

    private void AcceptIncoming(StreamSocket socket)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            RfcommTransport.Close(socket);
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || _active is not null || _bluetoothOn != true)
                RfcommTransport.Close(socket);
            else
                BeginConnection("Incoming connection", target: null, socket);
        }));
    }

    private void BeginConnection(string name, BluetoothDeviceRow? target, StreamSocket? incoming)
    {
        var link = new ActiveLink(name);
        _active = link;
        _phase = target is null ? LinkPhase.Handshaking : LinkPhase.Connecting;
        HideError();
        if (target is not null)
            SelectChat(null);
        else
            UpdateControls();
        link.Completion = RunConnectionAsync(link, target, incoming);
    }

    private async Task RunConnectionAsync(ActiveLink attempt, BluetoothDeviceRow? target, StreamSocket? incoming)
    {
        CancellationToken cancellationToken = attempt.Cancellation.Token;
        try
        {
            if (incoming is not null)
            {
                attempt.Transport = new RfcommLink(incoming);
                incoming = null;
            }
            else
            {
                using var dialDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dialDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                attempt.Transport = await RfcommTransport.ConnectAsync(target!, dialDeadline.Token);
            }
            cancellationToken.ThrowIfCancellationRequested();

            _phase = LinkPhase.Handshaking;
            UpdateControls();
            using (var helloDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                helloDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                using var abort = helloDeadline.Token.Register(attempt.Transport.Abort);
                attempt.Channel = await Handshake.RunAsync(attempt.Transport.Input, attempt.Transport.Output,
                    _store.Identity, _store.CheckKnownIdentity, helloDeadline.Token);
                helloDeadline.Token.ThrowIfCancellationRequested();
            }
            cancellationToken.ThrowIfCancellationRequested();

            Contact contact = _store.RecordPeer(attempt.Channel.Peer);
            _phase = LinkPhase.Secure;
            LogSecurity($"Handshake OK with {contact.Name} ({contact.Id}).");
            RefreshChats();
            if (_selectedPeerId is null)
                SelectChat(contact.Id);
            else
                UpdateControls();
            await SendPendingReadReceiptsAsync(attempt);
            await ReceiveAsync(attempt);
            if (!cancellationToken.IsCancellationRequested)
                ShowError($"{contact.Name} disconnected.");
        }
        catch (Exception) when (_closing || cancellationToken.IsCancellationRequested)
        {
        }
        catch (IdentityChangedException ex)
        {
            LogSecurity($"Handshake rejected. {ex.Message}");
            ShowError($"Handshake failed. {ex.Message}");
        }
        catch (Exception ex)
        {
            switch (_phase)
            {
                case LinkPhase.Connecting:
                    ShowError(ex is BluetoothConnectionException ? ex.Message
                        : "Couldn't connect. Check that the device is paired and ENCRYNX is open on it.");
                    break;
                case LinkPhase.Handshaking:
                    string detail = ex is InvalidDataException or EndOfStreamException ? ex.Message
                        : "Check that the other device is running ENCRYNX in direct mode.";
                    LogSecurity($"Handshake rejected. {detail}");
                    ShowError($"Handshake failed. {detail}");
                    break;
                case LinkPhase.Secure:
                    if (ex is InvalidDataException)
                        LogSecurity($"Connection closed. {ex.Message}");
                    ShowError("The connection ended. Reconnect to continue chatting.");
                    break;
            }
        }
        finally
        {
            attempt.Stop();
            if (attempt.Channel is not null)
                await attempt.Channel.DisposeAsync();
            attempt.Transport?.Dispose();
            RfcommTransport.Close(incoming);
            attempt.Cancellation.Dispose();
            _active = null;
            _phase = LinkPhase.Idle;
            if (!_closing)
            {
                RefreshChats();
                UpdateControls();
            }
        }
    }

    private async Task ReceiveAsync(ActiveLink attempt)
    {
        SecureChannel channel = attempt.Channel!;
        string peerId = channel.Peer.Id;
        CancellationToken token = attempt.Cancellation.Token;
        var incomingMedia = new Dictionary<Guid, MediaTransfer.Incoming>();
        while (await channel.ReadAsync(token) is { } frame)
        {
            if (frame.Rejection is { } rejected)
            {
                LogSecurity(rejected switch
                {
                    SecureFrameRejection.Replay => "Replay or out-of-order secure frame dropped.",
                    SecureFrameRejection.IntegrityFailure => "Secure frame integrity check failed. Frame dropped.",
                    _ => "Invalid SEC envelope dropped."
                });
                continue;
            }

            ChatPayload? payload;
            try
            {
                payload = ChatPayloadCodec.Decode(frame.Plaintext);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
            {
                LogSecurity("Invalid secure message dropped.");
                continue;
            }

            if (payload is MediaStart start)
            {
                if (_store.HasMessage(start.Id) || incomingMedia.ContainsKey(start.Id) || incomingMedia.Count >= 3)
                {
                    LogSecurity("Duplicate or excess media transfer rejected.");
                    continue;
                }
                try
                {
                    incomingMedia[start.Id] = new MediaTransfer.Incoming(start);
                }
                catch (InvalidDataException ex)
                {
                    LogSecurity($"Media transfer rejected. {ex.Message}");
                }
                continue;
            }

            if (payload is MediaChunk chunk)
            {
                if (!incomingMedia.TryGetValue(chunk.Id, out MediaTransfer.Incoming? transfer))
                    continue;
                bool done;
                try
                {
                    done = transfer.Accept(chunk.Index, chunk.Data);
                }
                catch (InvalidDataException ex)
                {
                    incomingMedia.Remove(chunk.Id);
                    LogSecurity($"Media transfer rejected. {ex.Message}");
                    continue;
                }
                if (!done)
                    continue;
                incomingMedia.Remove(chunk.Id);
                await ReceiveMediaAsync(channel, transfer, token);
                continue;
            }

            if (payload is TextMessage message && _store.TryAddIncoming(peerId, message))
            {
                Task delivered = channel.SendAsync(ChatPayloadCodec.Encode(new Receipt(message.Id, DeliveryState.Delivered)),
                    token).AsTask();
                bool viewing = IsViewing(peerId);
                RefreshChats();
                if (_selectedPeerId == peerId)
                    RefreshMessages(scrollToEnd: _atLatest);
                if (!viewing)
                    NotifyIncoming(channel.Peer.Id, channel.Peer.Name, message.Text);
                await delivered;
                await MarkVisibleChatReadAsync();
            }
            else if (payload is Receipt receipt && _store.AdvanceOutgoing(peerId, receipt.Id, receipt.State) &&
                     _selectedPeerId == peerId)
            {
                RefreshMessages();
            }
        }
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _active?.Stop();
        UpdateControls();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_canClose)
            return;
        e.Cancel = true;
        if (_closing)
            return;

        _closing = true;
        _radioTimer.Stop();
        if (_capture is not null)
            await StopRecordingAsync(send: false);
        CleanupMedia();
        _lifetime.Cancel();
        _roomNetwork?.Dispose();
        try
        {
            _listener.Stop();
        }
        catch (Exception)
        {
            // The listener's socket is released even if Windows already stopped advertising.
        }

        var attempt = _active;
        attempt?.Stop();
        if (attempt?.Completion is { } completion)
            await completion;

        _lifetime.Dispose();
        _canClose = true;
        await Dispatcher.Yield();
        Close();
    }

    private void LogSecurity(string message)
    {
        if (_securityEvents.Count == 1 && _securityEvents[0] == "No security events yet.")
            _securityEvents.Clear();
        _securityEvents.Insert(0, $"{DateTime.Now:HH:mm:ss}   {message}");
        if (_securityEvents.Count > 50)
            _securityEvents.RemoveAt(_securityEvents.Count - 1);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorBanner.Visibility = Visibility.Collapsed;

    private void DismissError_Click(object sender, RoutedEventArgs e) => HideError();

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException;

    private enum LinkPhase { Idle, Connecting, Handshaking, Secure }

    private sealed class ActiveLink(string name)
    {
        public string Name { get; } = name;
        public CancellationTokenSource Cancellation { get; } = new();
        public RfcommLink? Transport { get; set; }
        public SecureChannel? Channel { get; set; }
        public Task? Completion { get; set; }
        public bool SendingReadReceipts { get; set; }

        public void Stop()
        {
            Cancellation.Cancel();
            Transport?.Abort();
        }
    }
}
