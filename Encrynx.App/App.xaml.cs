using System.Windows;
using Encrynx.Core.Storage;

namespace Encrynx.App;

public partial class App : Application
{
    private Mutex? _instance;
    private bool _ownsMutex;
    private LocalStore? _store;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            _instance = new Mutex(false, @"Local\ENCRYNX");
            try
            {
                _ownsMutex = _instance.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }

            if (!_ownsMutex)
            {
                MessageBox.Show("ENCRYNX is already open.", "ENCRYNX", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            _store = LocalStore.Open();
            MainWindow = new MainWindow(_store);
            MainWindow.Show();
            DesktopShortcut.EnsureOnFirstRun();
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or
                                      System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            MessageBox.Show("ENCRYNX couldn't open its protected files for this Windows account.",
                "ENCRYNX", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _store?.Dispose();
        if (_ownsMutex)
            _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
