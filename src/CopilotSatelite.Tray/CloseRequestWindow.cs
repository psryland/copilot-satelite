using System.Runtime.InteropServices;

namespace CopilotSatelite.Tray;

// A hidden top-level window that ends the tray's message loop when Windows asks the application to close.
// Installers (through the Restart Manager) and Windows sign-out send these requests to top-level windows only.
// The tray has no other window that handles them, so without this the request removes the icon but leaves the process running.
internal sealed class CloseRequestWindow : NativeWindow, IDisposable
{
	private const int WM_CLOSE = 0x0010;
	private const int WM_QUERYENDSESSION = 0x0011;
	private const int WM_ENDSESSION = 0x0016;

	// Restart only when the Restart Manager closed the process, such as during an upgrade.
	// Sign-in start-up already covers a reboot, and a crash or hang should not loop.
	private const int RESTART_NO_CRASH = 1;
	private const int RESTART_NO_HANG = 2;
	private const int RESTART_NO_REBOOT = 8;

	// Create the window on the calling thread, which must be the thread running the message loop.
	public CloseRequestWindow()
	{
		// A window without WS_VISIBLE is never shown but still receives the close requests.
		CreateHandle(new CreateParams { Caption = "Copilot Satelite" });

		// Ask Windows to start the tray again after an installer closes it, so an upgrade does not leave it stopped.
		_ = RegisterApplicationRestart(null, RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT);
	}

	public void Dispose()
	{
		DestroyHandle();
	}

	protected override void WndProc(ref Message m)
	{
		// Agree to every close request, and leave the message loop when the close happens, so the owner disposes everything normally.
		switch (m.Msg)
		{
			case WM_QUERYENDSESSION:
			{
				m.Result = 1;
				return;
			}
			case WM_ENDSESSION:
			{
				if (m.WParam != 0)
					Application.ExitThread();

				return;
			}
			case WM_CLOSE:
			{
				Application.ExitThread();
				return;
			}
			default:
			{
				base.WndProc(ref m);
				return;
			}
		}
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern int RegisterApplicationRestart(string? command_line, int flags);
}
