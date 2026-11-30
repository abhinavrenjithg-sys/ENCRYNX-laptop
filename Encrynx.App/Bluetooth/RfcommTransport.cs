using System.IO;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace Encrynx.App.Bluetooth;

internal static class RfcommTransport
{
    internal static readonly Guid ServiceUuid = new("7f3c2a10-5b8e-4c1d-9a6f-e3b2c1d0a9f8");

    internal const SocketProtectionLevel ProtectionLevel =
        SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication;

    public static async Task<bool> IsBluetoothOnAsync(CancellationToken cancellationToken)
    {
        BluetoothAdapter? adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken);
        if (adapter is null || !adapter.IsClassicSupported)
            return false;

        Radio? radio = await adapter.GetRadioAsync().AsTask(cancellationToken);
        return radio?.State == RadioState.On;
    }

    public static async Task<BluetoothDeviceRow[]> FindDevicesAsync(bool paired, CancellationToken cancellationToken)
    {
        DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(
            BluetoothDevice.GetDeviceSelectorFromPairingState(paired)).AsTask(cancellationToken);
        var rows = new List<BluetoothDeviceRow>();
        foreach (DeviceInformation device in devices.Where(device => paired || device.Pairing.CanPair))
        {
            // Headphones, speakers, mice and watches can never run ENCRYNX, so leave them out.
            BluetoothMajorClass? major = null;
            try
            {
                using BluetoothDevice? bluetooth = await BluetoothDevice.FromIdAsync(device.Id).AsTask(cancellationToken);
                major = bluetooth?.ClassOfDevice.MajorClass;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
            if (major is BluetoothMajorClass.AudioVideo or BluetoothMajorClass.Peripheral
                or BluetoothMajorClass.Wearable or BluetoothMajorClass.Imaging or BluetoothMajorClass.Toy
                or BluetoothMajorClass.Health)
                continue;
            rows.Add(new BluetoothDeviceRow(device));
        }
        // The same device can be listed twice (classic and LE). Show each name once.
        return rows.GroupBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => group.First())
            .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static async Task<RfcommLink> ConnectAsync(BluetoothDeviceRow row, CancellationToken cancellationToken)
    {
        BluetoothDevice? device = await BluetoothDevice.FromIdAsync(row.Device.Id).AsTask(cancellationToken);
        if (device is null)
            throw new BluetoothConnectionException("Windows can't reach this device. Check that it's in range and paired.");

        RfcommDeviceService? service = null;
        StreamSocket? socket = null;
        try
        {
            if (!device.DeviceInformation.Pairing.IsPaired)
                throw new BluetoothConnectionException("This device isn't paired. Pair it in Windows Bluetooth settings first.");

            RfcommDeviceServicesResult result = await device.GetRfcommServicesForIdAsync(
                RfcommServiceId.FromUuid(ServiceUuid), BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            foreach (RfcommDeviceService candidate in result.Services)
            {
                if (service is null)
                    service = candidate;
                else
                    candidate.Dispose();
            }

            if (service is null)
            {
                if (result.Error == BluetoothError.RadioNotAvailable || result.Error == BluetoothError.DisabledByUser)
                    throw new BluetoothConnectionException("Bluetooth is off. Turn it on in Windows Settings.");

                throw new BluetoothConnectionException(
                    "ENCRYNX couldn't be reached. Open it in direct mode on the paired device and try again.");
            }

            socket = new StreamSocket();
            await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName, ProtectionLevel)
                .AsTask(cancellationToken);
            var link = new RfcommLink(socket, service, device);
            socket = null;
            service = null;
            device = null;
            return link;
        }
        finally
        {
            Close(socket);
            Close(service);
            Close(device);
        }
    }

    internal static void Close(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The transport may already be closed by Windows when its radio or remote device disappears.
        }
    }
}

internal sealed record BluetoothDeviceRow(DeviceInformation Device)
{
    public string Name => string.IsNullOrWhiteSpace(Device.Name) ? "Unnamed Bluetooth device" : Device.Name;
}

internal sealed class BluetoothConnectionException(string message) : IOException(message);

internal sealed class RfcommLink : IDisposable
{
    private StreamSocket? _socket;
    private readonly RfcommDeviceService? _service;
    private readonly BluetoothDevice? _device;

    public RfcommLink(StreamSocket socket, RfcommDeviceService? service = null, BluetoothDevice? device = null)
    {
        _socket = socket;
        _service = service;
        _device = device;
        Input = socket.InputStream.AsStreamForRead(bufferSize: 0);
        try
        {
            Output = socket.OutputStream.AsStreamForWrite(bufferSize: 0);
        }
        catch
        {
            RfcommTransport.Close(Input);
            throw;
        }
    }

    public Stream Input { get; }
    public Stream Output { get; }

    public void Abort() => RfcommTransport.Close(Interlocked.Exchange(ref _socket, null));

    public void Dispose()
    {
        Abort();
        RfcommTransport.Close(Input);
        RfcommTransport.Close(Output);
        RfcommTransport.Close(_service);
        RfcommTransport.Close(_device);
    }
}

internal sealed class RfcommListener(Action<StreamSocket> connectionReceived)
{
    private RfcommServiceProvider? _provider;
    private StreamSocketListener? _listener;

    public bool IsListening => _listener is not null;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (IsListening)
            return;

        RfcommServiceProvider provider = await RfcommServiceProvider.CreateAsync(
            RfcommServiceId.FromUuid(RfcommTransport.ServiceUuid)).AsTask(cancellationToken);
        var listener = new StreamSocketListener();
        try
        {
            listener.ConnectionReceived += OnConnectionReceived;
            await listener.BindServiceNameAsync(provider.ServiceId.AsString(), RfcommTransport.ProtectionLevel)
                .AsTask(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            using var sdp = new DataWriter();
            sdp.WriteByte(0x25); // SDP text string with an 8-bit length.
            sdp.WriteByte(7);
            sdp.WriteBytes("ENCRYNX"u8.ToArray());
            provider.SdpRawAttributes.Add(0x0100, sdp.DetachBuffer());
            provider.StartAdvertising(listener);
            _provider = provider;
            _listener = listener;
        }
        catch
        {
            listener.ConnectionReceived -= OnConnectionReceived;
            RfcommTransport.Close(listener);
            throw;
        }
    }

    public void Stop()
    {
        RfcommServiceProvider? provider = _provider;
        StreamSocketListener? listener = _listener;
        _provider = null;
        _listener = null;
        try
        {
            provider?.StopAdvertising();
        }
        finally
        {
            if (listener is not null)
            {
                listener.ConnectionReceived -= OnConnectionReceived;
                RfcommTransport.Close(listener);
            }
        }
    }

    private void OnConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args) =>
        connectionReceived(args.Socket);
}
