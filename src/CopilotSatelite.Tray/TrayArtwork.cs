using System.Drawing;
using System.Reflection;

namespace CopilotSatelite.Tray;

// Loads the application artwork. The icon file holds several sizes, and Windows is picky about which one it is
// given: handing it a large image to shrink produces a smudge at the sizes the tray actually uses.
internal static class TrayArtwork
{
	private const string Resource = "CopilotSatelite.Tray.app.ico";

	// The icon at the size Windows currently wants for a notification area, taken from the matching entry in the
	// file rather than scaled from another one.
	public static Icon Small()
	{
		return Load(SystemInformation.SmallIconSize);
	}

	public static Icon Large()
	{
		return Load(SystemInformation.IconSize);
	}

	private static Icon Load(Size size)
	{
		using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource)
			?? throw new InvalidOperationException($"The application artwork ({Resource}) is missing from this build.");

		return new Icon(stream, size);
	}
}
