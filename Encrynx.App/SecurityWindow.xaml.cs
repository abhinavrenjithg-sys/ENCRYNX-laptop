using System.Collections.ObjectModel;
using System.Windows;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;

namespace Encrynx.App;

public partial class SecurityWindow : Window
{
    internal SecurityWindow(DeviceIdentity identity, Contact? peer, ObservableCollection<string> events)
    {
        InitializeComponent();
        LocalTitle.Text = "This PC";
        LocalFingerprint.Text = identity.Fingerprint;
        RemoteTitle.Text = peer?.Name ?? "Peer";
        RemoteFingerprint.Text = peer is null ? "Connect to a device" : ProtocolCrypto.FingerprintFor(peer.PublicKey);
        EventsList.ItemsSource = events;
        VerifyButton.IsEnabled = peer is { Verified: false };
        if (peer is { Verified: true })
            VerifyButton.Content = "Verified ✓";
    }

    private void Verify_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
