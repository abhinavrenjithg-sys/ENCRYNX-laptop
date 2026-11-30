using System.Windows;
using Encrynx.Core.Mesh;

namespace Encrynx.App;

public partial class EntryWindow : Window
{
    private readonly EntryKind _kind;
    public string Value => _kind == EntryKind.JoinRoom
        ? Encrynx.Core.Protocol.InviteLinks.ExtractRoomCode(ValueInput.Text) ?? ValueInput.Text.Trim()
        : ValueInput.Text.Trim();

    internal EntryWindow(EntryKind kind, string initial = "")
    {
        _kind = kind;
        InitializeComponent();
        (Title, Description.Text, InputLabel.Content, ConfirmButton.Content) = kind switch
        {
            EntryKind.CreateRoom => ("Create a room", "Choose a four-digit code and share it with nearby ENCRYNX users.", "Room code", "Create room"),
            EntryKind.JoinRoom => ("Join a room", "Enter the 4-digit code, or paste a room link shared from Android or Windows.", "Room code", "Join room"),
            _ => ("Your display ID", "This name is shown to the devices you chat with.", "Display ID", "Save ID")
        };
        Heading.Text = Title;
        ValueInput.MaxLength = kind switch { EntryKind.DisplayId => 64, EntryKind.JoinRoom => 300, _ => 4 };
        ValueInput.Text = kind == EntryKind.CreateRoom ? RoomCodes.Generate() : initial;
        GenerateButton.Visibility = kind == EntryKind.CreateRoom ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            ValueInput.Focus();
            ValueInput.SelectAll();
        };
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        ValueInput.Text = RoomCodes.Generate();
        Validation.Visibility = Visibility.Collapsed;
        ValueInput.Focus();
        ValueInput.SelectAll();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        bool displayId = _kind == EntryKind.DisplayId;
        bool valid = displayId ? Value.Length is >= 1 and <= 64 && !Value.Any(char.IsControl) : RoomCodes.IsValid(Value);
        if (!valid)
        {
            Validation.Text = displayId ? "Enter 1 to 64 printable characters." : "Enter exactly four digits.";
            Validation.Visibility = Visibility.Visible;
            ValueInput.Focus();
            return;
        }
        DialogResult = true;
    }
}

internal enum EntryKind { DisplayId, CreateRoom, JoinRoom }
