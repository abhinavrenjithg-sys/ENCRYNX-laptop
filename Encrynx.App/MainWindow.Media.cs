using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Encrynx.Core.Protocol;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace Encrynx.App;

public partial class MainWindow
{
    private const int MaxPhotoEdge = 1600;
    private readonly Dictionary<Guid, ImageSource> _thumbnails = [];
    private readonly MediaPlayer _player = new();
    private readonly DispatcherTimer _recordTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "ENCRYNX", Guid.NewGuid().ToString("N"));
    private Guid? _playingId;
    private MediaCapture? _capture;
    private StorageFile? _recording;
    private Stopwatch? _recordClock;
    private bool _sendingMedia;

    private void InitializeMedia()
    {
        _player.MediaEnded += (_, _) => StopVoice();
        _player.MediaFailed += (_, _) =>
        {
            StopVoice();
            ShowError("This voice note couldn't be played on this PC.");
        };
        _recordTimer.Tick += async (_, _) =>
        {
            if (_recordClock is null)
                return;
            TimeSpan elapsed = _recordClock.Elapsed;
            RecordStatus.Text = $"Recording  {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}  ·  click the mic again to send";
            if (elapsed.TotalMilliseconds >= MediaTransfer.MaxVoiceMs)
                await StopRecordingAsync(send: true);
        };
    }

    private void CleanupMedia()
    {
        _recordTimer.Stop();
        _player.Close();
        try { _capture?.Dispose(); }
        catch (Exception) { }
        try
        {
            if (Directory.Exists(_tempDirectory))
                Directory.Delete(_tempDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool CanSendMedia() => !_sendingMedia && IsConnectedChat();

    private ImageSource? ThumbnailFor(Guid id)
    {
        if (_thumbnails.TryGetValue(id, out ImageSource? cached))
            return cached;
        byte[]? data;
        try
        {
            data = _store.ReadMedia(id);
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException)
        {
            return null;
        }
        if (data is null)
            return null;
        try
        {
            BitmapImage image = LoadBitmap(data, decodeWidth: 520);
            _thumbnails[id] = image;
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static BitmapImage LoadBitmap(byte[] data, int decodeWidth = 0)
    {
        using var stream = new MemoryStream(data);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodeWidth > 0)
            image.DecodePixelWidth = decodeWidth;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private async Task ReceiveMediaAsync(SecureChannel channel, MediaTransfer.Incoming transfer, CancellationToken token)
    {
        string peerId = channel.Peer.Id;
        MediaStart start = transfer.Start;
        byte[] file;
        try
        {
            file = transfer.Assemble();
        }
        catch (InvalidDataException ex)
        {
            LogSecurity($"Integrity check failed for a received file. {ex.Message}");
            ShowError("A file failed its integrity check and was rejected.");
            return;
        }

        string label = MediaTransfer.Label(start.Kind, start.DurationMs);
        try
        {
            _store.SaveMedia(start.Id, file);
            if (!_store.TryAddIncoming(peerId, new TextMessage(start.Id, label, start.Timestamp),
                    mediaKind: start.Kind, mediaDurationMs: start.DurationMs))
                return;
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException)
        {
            _store.DeleteMedia(start.Id);
            ShowError("A file arrived but couldn't be saved on this PC.");
            return;
        }

        Task delivered = channel.SendAsync(ChatPayloadCodec.Encode(new Receipt(start.Id, DeliveryState.Delivered)),
            token).AsTask();
        bool viewing = IsViewing(peerId);
        RefreshChats();
        if (_selectedPeerId == peerId)
            RefreshMessages(scrollToEnd: _atLatest);
        if (!viewing)
            NotifyIncoming(peerId, channel.Peer.Name, label);
        await delivered;
        await MarkVisibleChatReadAsync();
    }

    private async void AttachPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (!CanSendMedia())
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Send a photo",
            Filter = "Photos|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        byte[] jpeg;
        try
        {
            string path = dialog.FileName;
            jpeg = await Task.Run(() => EncodePhoto(path));
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException
                                       or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError("That picture couldn't be opened. Try a JPEG or PNG photo.");
            return;
        }
        await SendMediaAsync(MediaTransfer.KindImage, MediaTransfer.MimeImage, jpeg, 0);
    }

    /// <summary>Resizes and compresses a picture to a JPEG under the 1 MB transfer limit.</summary>
    private static byte[] EncodePhoto(string path)
    {
        BitmapSource source;
        using (var stream = File.OpenRead(path))
        {
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile
                | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            source = decoder.Frames[0];
            source = ApplyOrientation(source, decoder.Frames[0].Metadata as BitmapMetadata);
        }
        if (source.Format != PixelFormats.Bgr24 && source.Format != PixelFormats.Bgr32)
            source = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);

        foreach (int edge in new[] { MaxPhotoEdge, 1280, 1024, 800 })
        {
            double scale = Math.Min(1.0, edge / (double)Math.Max(source.PixelWidth, source.PixelHeight));
            BitmapSource sized = scale < 1.0 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
            foreach (int quality in new[] { 85, 72, 60 })
            {
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(sized));
                using var output = new MemoryStream();
                encoder.Save(output);
                if (output.Length <= MediaTransfer.MaxFileBytes)
                    return output.ToArray();
            }
        }
        throw new InvalidOperationException("The photo is too large to send.");
    }

    private static BitmapSource ApplyOrientation(BitmapSource source, BitmapMetadata? metadata)
    {
        object? value = null;
        try
        {
            if (metadata?.ContainsQuery("System.Photo.Orientation") == true)
                value = metadata.GetQuery("System.Photo.Orientation");
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { }
        int angle = value is ushort orientation ? orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 } : 0;
        return angle == 0 ? source : new TransformedBitmap(source, new RotateTransform(angle));
    }

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_capture is not null)
        {
            await StopRecordingAsync(send: true);
            return;
        }
        if (!CanSendMedia())
            return;

        try
        {
            Directory.CreateDirectory(_tempDirectory);
            var capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Audio,
                MediaCategory = MediaCategory.Speech
            });
            StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(_tempDirectory);
            _recording = await folder.CreateFileAsync($"{Guid.NewGuid():N}.m4a", CreationCollisionOption.GenerateUniqueName);
            capture.Failed += (_, _) => Dispatcher.BeginInvoke(async () => await StopRecordingAsync(send: false));
            await capture.StartRecordToStorageFileAsync(MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low), _recording);
            _capture = capture;
            _recordClock = Stopwatch.StartNew();
            _recordTimer.Start();
            RecordStatus.Text = "Recording  0:00  ·  click the mic again to send";
            RecordBar.Visibility = Visibility.Visible;
            RecordButton.Content = "■";
            RecordButton.ToolTip = "Stop and send the voice note";
            UpdateComposer();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or IOException
                                       or InvalidOperationException or ArgumentException)
        {
            ResetRecordingUi();
            ShowError("The microphone isn't available. In Windows Settings › Privacy › Microphone, allow desktop apps to use it.");
        }
    }

    private void CancelRecording_Click(object sender, RoutedEventArgs e) => _ = StopRecordingAsync(send: false);

    private async Task StopRecordingAsync(bool send)
    {
        MediaCapture? capture = _capture;
        StorageFile? file = _recording;
        long durationMs = _recordClock?.ElapsedMilliseconds ?? 0;
        _capture = null;
        _recording = null;
        _recordClock = null;
        _recordTimer.Stop();
        ResetRecordingUi();
        if (capture is null)
            return;

        byte[]? audio = null;
        try
        {
            await capture.StopRecordAsync();
            if (send && file is not null)
                audio = await File.ReadAllBytesAsync(file.Path);
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (send)
                ShowError("The voice note couldn't be recorded.");
        }
        finally
        {
            capture.Dispose();
            if (file is not null)
            {
                try { File.Delete(file.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        if (audio is null || !send)
            return;
        if (durationMs < 700)
        {
            ShowError("Hold on a little longer: voice notes need at least a second of audio.");
            return;
        }
        if (audio.Length > MediaTransfer.MaxFileBytes)
        {
            ShowError("The voice note is too large to send.");
            return;
        }
        await SendMediaAsync(MediaTransfer.KindVoice, MediaTransfer.MimeVoice, audio,
            Math.Min(durationMs, MediaTransfer.MaxVoiceMs));
    }

    private void ResetRecordingUi()
    {
        RecordBar.Visibility = Visibility.Collapsed;
        RecordButton.Content = "🎙";
        RecordButton.ToolTip = "Record a voice note";
        UpdateComposer();
    }

    private async Task SendMediaAsync(string kind, string mime, byte[] data, long durationMs)
    {
        if (!CanSendMedia() || _selectedPeerId is not { } peerId || _active is not { Channel: { } channel } attempt)
            return;

        var id = Guid.NewGuid();
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        string label = MediaTransfer.Label(kind, durationMs);
        try
        {
            _store.SaveMedia(id, data);
            _store.AddOutgoing(peerId, new TextMessage(id, label, timestamp), kind, durationMs);
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException)
        {
            _store.DeleteMedia(id);
            ShowError("The file couldn't be saved. Check access to your ENCRYNX data folder and try again.");
            return;
        }

        HideError();
        _sendingMedia = true;
        UpdateComposer();
        RefreshMessages(scrollToEnd: true);
        var state = DeliveryState.Sent;
        try
        {
            byte[][] chunks = MediaTransfer.Split(data);
            await channel.SendAsync(ChatPayloadCodec.Encode(new MediaStart(id, kind, mime, data.Length, chunks.Length,
                SHA256.HashData(data), timestamp, durationMs)), attempt.Cancellation.Token);
            for (int i = 0; i < chunks.Length; i++)
            {
                await channel.SendAsync(ChatPayloadCodec.Encode(new MediaChunk(id, i, chunks[i])),
                    attempt.Cancellation.Token);
                SendProgress.Text = chunks.Length > 1 ? $"Sending {(i + 1) * 100 / chunks.Length}%" : "";
            }
        }
        catch (Exception)
        {
            state = DeliveryState.Failed;
            if (!_closing && ReferenceEquals(_active, attempt))
            {
                ShowError("The file couldn't be sent. Reconnect and try again.");
                attempt.Stop();
            }
        }
        finally
        {
            _sendingMedia = false;
            SendProgress.Text = "";
        }

        try
        {
            _store.AdvanceOutgoing(peerId, id, state);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
        }
        if (!_closing)
        {
            UpdateComposer();
            if (_selectedPeerId == peerId)
                RefreshMessages(scrollToEnd: true);
        }
    }

    private void OpenPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid id })
            return;
        byte[]? data = null;
        try
        {
            data = _store.ReadMedia(id);
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException) { }
        if (data is null)
        {
            ShowError("This photo is no longer available on this PC.");
            return;
        }

        BitmapImage image;
        try
        {
            image = LoadBitmap(data);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException)
        {
            ShowError("This photo couldn't be opened.");
            return;
        }

        var viewer = new Window
        {
            Owner = this,
            Title = "Photo · ENCRYNX",
            Icon = Icon,
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x16, 0x26)),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(1100, Math.Max(480, image.PixelWidth + 40)),
            Height = Math.Min(820, Math.Max(360, image.PixelHeight + 60)),
            Content = new Image { Source = image, Stretch = Stretch.Uniform, Margin = new Thickness(16) }
        };
        viewer.KeyDown += (_, args) =>
        {
            if (args.Key == System.Windows.Input.Key.Escape)
                viewer.Close();
        };
        viewer.Show();
    }

    private void PlayVoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid id })
            return;
        if (_playingId == id)
        {
            StopVoice();
            return;
        }

        byte[]? data = null;
        try
        {
            data = _store.ReadMedia(id);
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is CryptographicException) { }
        if (data is null)
        {
            ShowError("This voice note is no longer available on this PC.");
            return;
        }

        try
        {
            Directory.CreateDirectory(_tempDirectory);
            string path = Path.Combine(_tempDirectory, $"play-{id:N}.m4a");
            File.WriteAllBytes(path, data);
            StopVoice();
            _playingId = id;
            _player.Open(new Uri(path));
            _player.Play();
            RefreshMessages();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("This voice note couldn't be played.");
        }
    }

    private void StopVoice()
    {
        if (_playingId is null)
            return;
        _player.Stop();
        _player.Close();
        _playingId = null;
        if (!_closing)
            RefreshMessages();
    }

    private void NotifyIncoming(string peerId, string name, string preview)
    {
        ShowMessageNotice(peerId, name);
        NoticeText.Text = $"{name}: {(preview.Length > 60 ? preview[..60] + "…" : preview)}";
        if (!IsActive)
            FlashTaskbar();
    }

    private void FlashTaskbar()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = handle,
            Flags = 0x3 | 0xC, // FLASHW_ALL | FLASHW_TIMERNOFG
            Count = 5,
            Timeout = 0
        };
        FlashWindowEx(ref info);
        System.Media.SystemSounds.Asterisk.Play();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
