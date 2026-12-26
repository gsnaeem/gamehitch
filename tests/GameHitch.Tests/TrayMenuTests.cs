using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using GameHitch.App;

namespace GameHitch.Tests;

/// <summary>Opens a real menu for a moment. A menu that closes itself can't be seen by looking at messages alone.</summary>
public class TrayMenuTests
{
    [DllImport("user32.dll")] private static extern void mouse_event(int flags, int dx, int dy, int data, IntPtr extra);

    [Fact]
    public void TheMenuStaysOpenUntilItIsClosed()
    {
        bool opened = false, stayed = false;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.UnhandledException += (_, e) => { error = e.Exception; e.Handled = true; dispatcher.InvokeShutdown(); };
            dispatcher.BeginInvoke(async () =>
            {
                using var owner = new HwndSource(new HwndSourceParameters("GameHitchTrayTest") { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 });
                // Another window taking the foreground closes a menu, rightly. That can happen on a PC in use, so it gets three tries.
                for (int i = 0; i < 3 && !stayed; i++)
                {
                    var menu = new ContextMenu();
                    menu.Items.Add(new MenuItem { Header = "GameHitch test" });
                    menu.Opened += (_, _) => opened = true;
                    mouse_event(1, 0, 0, 0, 0);                    // no movement: lets this process take the foreground, as a click does
                    TrayIcon.OpenMenu(menu, owner.Handle);
                    await Task.Delay(700);
                    stayed = menu.IsOpen;
                    menu.IsOpen = false;
                }
                dispatcher.InvokeShutdown();
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the menu thread did not finish");
        Assert.Null(error);
        Assert.True(opened, "the menu did not open");
        Assert.True(stayed, "the menu closed by itself");
    }
}
