using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Encrynx.Core.Protocol;
using QRCoder;

namespace Encrynx.App;

/// <summary>Shows a QR code and link (this PC's invite, or a room), and accepts a pasted link or code.</summary>
public partial class InviteWindow : Window
{
    private readonly string _link;
    private readonly string _message;

    public string? RoomCode { get; private set; }
    public PeerIdentity? Peer { get; private set; }

    internal InviteWindow(string heading, string detail, string qrText, string link, string message)
    {
        InitializeComponent();
        Heading.Text = heading;
        Detail.Text = detail;
        _link = link;
        _message = message;
        LinkBox.Text = link;
        QrImage.Source = Qr(qrText);
        try
        {
            string clip = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            if (clip != link && (clip.Contains("encrynx://") || clip.Contains("encrynx.netlify.app/")))
                PasteBox.Text = clip.Trim();
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private static BitmapImage Qr(string text)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        byte[] png = new PngByteQRCode(data).GetGraphic(8);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e) => Copy(_link);
    private void CopyMessage_Click(object sender, RoutedEventArgs e) => Copy(_message);

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        string text = PasteBox.Text;
        string? code = InviteLinks.ExtractRoomCode(text);
        if (code is not null)
        {
            RoomCode = code;
            DialogResult = true;
            return;
        }
        try
        {
            Peer = InviteLinks.ParsePeer(text);
            DialogResult = true;
        }
        catch (InvalidDataException ex)
        {
            Validation.Text = string.IsNullOrWhiteSpace(text) ? "Paste a link or type a 4-digit room code." : ex.Message;
            Validation.Visibility = Visibility.Visible;
        }
    }
}
