using System.IO;
using System.Windows.Threading;
using Encrynx.Core.Mesh;
using Encrynx.Core.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace Encrynx.App.Bluetooth;

internal sealed class BleRoomNetwork : IDisposable
{
    private static readonly Guid ServiceId = new("5c1b9e0a-7d2f-4e8b-a3c6-0f9d8e7b6a51");
    private static readonly Guid PacketId = new("5c1b9e0b-7d2f-4e8b-a3c6-0f9d8e7b6a51");
    private const int MaxLinks = 6;

    private readonly Dispatcher _dispatcher;
    private readonly RoomMesh _mesh;
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _announcementTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly Dictionary<ulong, Link> _outbound = [];
    private readonly Dictionary<string, Link> _inbound = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, long> _retryAfter = [];
    private readonly HashSet<ulong> _dialing = [];
    private BluetoothLEAdvertisementWatcher? _watcher;
    private GattServiceProvider? _provider;
    private GattLocalCharacteristic? _characteristic;
    private long _lastAnnouncement;
    private bool _disposed;

    public BleRoomNetwork(Dispatcher dispatcher, DeviceIdentity identity, Func<string, PeerIdentity?> knownPeer)
    {
        _dispatcher = dispatcher;
        _mesh = new RoomMesh(identity, knownPeer);
        _announcementTimer.Tick += async (_, _) => await AnnounceAsync();
    }

    public event Action? Changed;
    public event Action<RoomMessage>? MessageReceived;
    public event Action<string>? SecurityEvent;
    public bool Running { get; private set; }
    public int LinkCount => _outbound.Values.Count(link => link.CanSend) + _inbound.Values.Count(link => link.CanSend);

    public void Join(string code) => _mesh.JoinRoom(code);
    public void Leave(string code) => _mesh.LeaveRoom(code);

    public async Task<bool> StartAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        BluetoothAdapter? adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(deadline.Token);
        if (adapter is null || !adapter.IsLowEnergySupported)
            return false;
        Radio? radio = await adapter.GetRadioAsync().AsTask(deadline.Token);
        if (radio?.State != RadioState.On)
            return false;

        if (adapter.IsPeripheralRoleSupported)
            await StartAdvertisingAsync(deadline.Token);
        if (adapter.IsCentralRoleSupported)
        {
            try
            {
                _watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
                _watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(ServiceId);
                _watcher.Received += AdvertisementReceived;
                _watcher.Stopped += WatcherStopped;
                _watcher.Start();
            }
            catch (Exception ex) when (!deadline.IsCancellationRequested && _provider is not null)
            {
                SecurityEvent?.Invoke($"BLE scan unavailable ({ex.HResult:X8}). Room advertising is active.");
                StopWatcher();
            }
        }

        Running = _provider is not null || _watcher is not null;
        if (Running)
            _announcementTimer.Start();
        Changed?.Invoke();
        return Running;
    }

    public Task<int> SendRoomMessageAsync(string code, TextMessage message) =>
        BroadcastAsync(_mesh.SendRoomMessage(code, message));

    public async Task AnnounceAsync()
    {
        if (_disposed || LinkCount == 0)
            return;
        _lastAnnouncement = Environment.TickCount64;
        await BroadcastAsync(_mesh.Announce(DateTimeOffset.UtcNow));
    }

    private async Task StartAdvertisingAsync(CancellationToken token)
    {
        try
        {
            GattServiceProviderResult created = await GattServiceProvider.CreateAsync(ServiceId).AsTask(token);
            if (created.Error != BluetoothError.Success)
                return;
            GattServiceProvider provider = created.ServiceProvider;
            GattLocalCharacteristicResult result = await provider.Service.CreateCharacteristicAsync(PacketId,
                new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = GattCharacteristicProperties.Write
                        | GattCharacteristicProperties.WriteWithoutResponse | GattCharacteristicProperties.Notify,
                    WriteProtectionLevel = GattProtectionLevel.Plain
                }).AsTask(token);
            if (result.Error != BluetoothError.Success)
                return;
            token.ThrowIfCancellationRequested();

            _provider = provider;
            _characteristic = result.Characteristic;
            _characteristic.WriteRequested += ServerWriteRequested;
            _characteristic.SubscribedClientsChanged += SubscribersChanged;
            provider.AdvertisementStatusChanged += AdvertisementStatusChanged;
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            StopAdvertising();
            SecurityEvent?.Invoke($"BLE advertising unavailable ({ex.HResult:X8}).");
        }
    }

    private void AdvertisementReceived(BluetoothLEAdvertisementWatcher watcher, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        ulong address = args.BluetoothAddress;
        BluetoothAddressType addressType = args.BluetoothAddressType;
        Dispatch(() => ConnectAsync(address, addressType));
    }

    private async Task ConnectAsync(ulong address, BluetoothAddressType addressType)
    {
        long now = Environment.TickCount64;
        if (_disposed || _outbound.Count + _dialing.Count >= MaxLinks || _dialing.Count >= 2 || _outbound.ContainsKey(address)
            || _retryAfter.GetValueOrDefault(address) > now || !_dialing.Add(address))
            return;
        _retryAfter[address] = now + 20_000;
        if (_retryAfter.Count > 64)
            _retryAfter.Remove(_retryAfter.MinBy(entry => entry.Value).Key);

        BluetoothLEDevice? device = null;
        GattDeviceService? service = null;
        Link? link = null;
        bool ready = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            CancellationToken token = deadline.Token;
            device = await BluetoothLEDevice.FromBluetoothAddressAsync(address, addressType).AsTask(token);
            if (device is null)
                return;
            GattDeviceServicesResult serviceResult = await device.GetGattServicesForUuidAsync(ServiceId, BluetoothCacheMode.Uncached)
                .AsTask(token);
            foreach (GattDeviceService candidate in serviceResult.Services)
            {
                if (service is null)
                    service = candidate;
                else
                    candidate.Dispose();
            }
            if (service is null)
                return;

            GattCharacteristicsResult characteristics = await service.GetCharacteristicsForUuidAsync(PacketId).AsTask(token);
            GattCharacteristic? characteristic = characteristics.Characteristics.FirstOrDefault();
            if (characteristic is null)
                return;

            link = new Link();
            Link route = link;
            BluetoothLEDevice connectedDevice = device;
            GattDeviceService connectedService = service;
            void Receive(GattCharacteristic sender, GattValueChangedEventArgs change)
            {
                byte[] bytes = BufferBytes(change.CharacteristicValue);
                Dispatch(() => ProcessFragmentAsync(route, bytes));
            }
            void ConnectionChanged(BluetoothLEDevice sender, object args)
            {
                if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                    Dispatch(() => RemoveOutboundAsync(address, route));
            }

            characteristic.ValueChanged += Receive;
            device.ConnectionStatusChanged += ConnectionChanged;
            link.Cleanup = () =>
            {
                characteristic.ValueChanged -= Receive;
                connectedDevice.ConnectionStatusChanged -= ConnectionChanged;
                RfcommTransport.Close(connectedService);
                RfcommTransport.Close(connectedDevice);
            };
            service = null;
            device = null;

            GattCommunicationStatus subscription = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(token);
            token.ThrowIfCancellationRequested();
            if (subscription != GattCommunicationStatus.Success)
                return;

            link.AttLimit = () => Math.Clamp(connectedService.Session.MaxPduSize - 3, 20, 514);
            link.WriteChunk = async (bytes, cancellation) =>
            {
                GattWriteResult sent = await characteristic.WriteValueWithResultAsync(ToBuffer(bytes), GattWriteOption.WriteWithResponse)
                    .AsTask(cancellation);
                return sent.Status == GattCommunicationStatus.Success;
            };
            _outbound.Add(address, link);
            ready = true;
            await AnnounceToAsync(link);
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Uncached GATT discovery can fail while an advertising device is moving out of range.
        }
        finally
        {
            _dialing.Remove(address);
            if (!ready)
                link?.Dispose();
            RfcommTransport.Close(service);
            RfcommTransport.Close(device);
        }
    }

    private Task RemoveOutboundAsync(ulong address, Link link)
    {
        if (_outbound.TryGetValue(address, out Link? current) && ReferenceEquals(current, link))
        {
            _outbound.Remove(address);
            link.Dispose();
            Changed?.Invoke();
        }
        return Task.CompletedTask;
    }

    private async void ServerWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            GattWriteRequest? request = await args.GetRequestAsync();
            if (request is null)
                return;
            if (request.Offset != 0 || request.Value.Length is <= 4 or > 514)
            {
                if (request.Option == GattWriteOption.WriteWithResponse)
                    request.RespondWithProtocolError(0x0D);
                return;
            }
            byte[] bytes = BufferBytes(request.Value);
            string id = args.Session.DeviceId.Id;
            if (request.Option == GattWriteOption.WriteWithResponse)
                request.Respond();
            Dispatch(() => _inbound.TryGetValue(id, out Link? link)
                ? ProcessFragmentAsync(link, bytes) : Task.CompletedTask);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The remote device can disconnect while Windows delivers the write request.
        }
    }

    private void SubscribersChanged(GattLocalCharacteristic sender, object args) =>
        Dispatch(() => RefreshSubscribersAsync(sender));

    private async Task RefreshSubscribersAsync(GattLocalCharacteristic characteristic)
    {
        if (_disposed || !ReferenceEquals(_characteristic, characteristic))
            return;
        GattSubscribedClient[] clients = characteristic.SubscribedClients.Take(MaxLinks).ToArray();
        var active = clients.Select(client => client.Session.DeviceId.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in _inbound.Keys.Where(id => !active.Contains(id)).ToArray())
        {
            _inbound[id].Dispose();
            _inbound.Remove(id);
        }
        var announcements = new List<Task>();
        foreach (GattSubscribedClient client in clients)
        {
            string id = client.Session.DeviceId.Id;
            if (_inbound.ContainsKey(id))
                continue;
            var link = new Link
            {
                AttLimit = () => Math.Clamp((int)client.MaxNotificationSize, 20, 514),
                WriteChunk = async (bytes, token) =>
                {
                    GattClientNotificationResult result = await characteristic.NotifyValueAsync(ToBuffer(bytes), client).AsTask(token);
                    return result.Status == GattCommunicationStatus.Success;
                }
            };
            _inbound.Add(id, link);
            announcements.Add(AnnounceToAsync(link));
        }
        Changed?.Invoke();
        await Task.WhenAll(announcements);
    }

    private async Task ProcessFragmentAsync(Link link, byte[] bytes)
    {
        if (_disposed || link.Disposed)
            return;
        byte[]? packet = link.Fragments.Accept(bytes, Environment.TickCount64);
        if (packet is null)
            return;

        MeshReception result = _mesh.Receive(packet, DateTimeOffset.UtcNow);
        if (result.Rejection is not null)
            SecurityEvent?.Invoke(result.Rejection);
        if (result.Message is not null)
            MessageReceived?.Invoke(result.Message);
        if (result.Relay is not null)
            await BroadcastAsync(result.Relay, link);
        if (result.NewPeer && Environment.TickCount64 - _lastAnnouncement > 3_000)
            await AnnounceAsync();
    }

    private async Task AnnounceToAsync(Link link)
    {
        _lastAnnouncement = Environment.TickCount64;
        await link.SendAsync(_mesh.Announce(DateTimeOffset.UtcNow), _stop.Token);
    }

    private async Task<int> BroadcastAsync(byte[] packet, Link? except = null)
    {
        if (_disposed)
            return 0;
        Task<bool>[] sends = _outbound.Values.Concat(_inbound.Values)
            .Where(link => !ReferenceEquals(link, except) && link.CanSend)
            .Select(link => link.SendAsync(packet, _stop.Token)).ToArray();
        bool[] results = await Task.WhenAll(sends);
        return results.Count(sent => sent);
    }

    private void WatcherStopped(BluetoothLEAdvertisementWatcher watcher, BluetoothLEAdvertisementWatcherStoppedEventArgs args) =>
        Dispatch(() =>
        {
            if (ReferenceEquals(_watcher, watcher) && args.Error != BluetoothError.Success)
            {
                SecurityEvent?.Invoke($"BLE scanning stopped ({args.Error}).");
                Dispose();
                Changed?.Invoke();
            }
            return Task.CompletedTask;
        });

    private void AdvertisementStatusChanged(GattServiceProvider provider, GattServiceProviderAdvertisementStatusChangedEventArgs args)
    {
        if (args.Status is not (GattServiceProviderAdvertisementStatus.Stopped or GattServiceProviderAdvertisementStatus.Aborted))
            return;
        Dispatch(() =>
        {
            if (ReferenceEquals(_provider, provider))
            {
                StopAdvertising();
                foreach (Link link in _inbound.Values)
                    link.Dispose();
                _inbound.Clear();
                if (_watcher is null)
                    Dispose();
                Changed?.Invoke();
            }
            return Task.CompletedTask;
        });
    }

    private void Dispatch(Func<Task> action)
    {
        if (_stop.IsCancellationRequested || _dispatcher.HasShutdownStarted)
            return;
        _dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_disposed)
                return;
            try { await action(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_disposed)
                    SecurityEvent?.Invoke($"BLE room operation ended ({ex.HResult:X8}).");
            }
        }));
    }

    private static IBuffer ToBuffer(byte[] bytes)
    {
        using var writer = new DataWriter();
        writer.WriteBytes(bytes);
        return writer.DetachBuffer();
    }

    private static byte[] BufferBytes(IBuffer buffer)
    {
        if (buffer.Length is <= 4 or > 514)
            return [];
        using var reader = DataReader.FromBuffer(buffer);
        byte[] bytes = new byte[buffer.Length];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private void StopWatcher()
    {
        if (_watcher is not { } watcher)
            return;
        _watcher = null;
        watcher.Received -= AdvertisementReceived;
        watcher.Stopped -= WatcherStopped;
        try { watcher.Stop(); }
        catch (InvalidOperationException) { }
    }

    private void StopAdvertising()
    {
        if (_characteristic is { } characteristic)
        {
            characteristic.WriteRequested -= ServerWriteRequested;
            characteristic.SubscribedClientsChanged -= SubscribersChanged;
            _characteristic = null;
        }
        if (_provider is { } provider)
        {
            _provider = null;
            provider.AdvertisementStatusChanged -= AdvertisementStatusChanged;
            try { provider.StopAdvertising(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Running = false;
        _stop.Cancel();
        _announcementTimer.Stop();
        StopWatcher();
        StopAdvertising();
        foreach (Link link in _inbound.Values.Concat(_outbound.Values))
            link.Dispose();
        _inbound.Clear();
        _outbound.Clear();
    }

    private sealed class Link : IDisposable
    {
        private readonly SemaphoreSlim _writer = new(1, 1);
        private int _queued;
        public MeshFragments Fragments { get; } = new();
        public Func<int> AttLimit { get; set; } = () => 20;
        public Func<byte[], CancellationToken, Task<bool>>? WriteChunk { get; set; }
        public Action? Cleanup { get; set; }
        public bool Disposed { get; private set; }
        public bool CanSend => !Disposed && WriteChunk is not null;

        public async Task<bool> SendAsync(byte[] packet, CancellationToken token)
        {
            if (!CanSend || _queued >= 32)
                return false;
            _queued++;
            try
            {
                await _writer.WaitAsync(token);
                try
                {
                    if (!CanSend)
                        return false;
                    byte[][] fragments = MeshFragments.Split(packet, AttLimit());
                    foreach (byte[] fragment in fragments)
                    {
                        if (!await WriteChunk!(fragment, token))
                            return false;
                    }
                    return fragments.Length > 0;
                }
                finally
                {
                    _writer.Release();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
            finally
            {
                _queued--;
            }
        }

        public void Dispose()
        {
            if (Disposed)
                return;
            Disposed = true;
            Cleanup?.Invoke();
        }
    }
}
