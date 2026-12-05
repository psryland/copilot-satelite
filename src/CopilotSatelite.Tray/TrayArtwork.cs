using System.Drawing;
using System.Reflection;
using CopilotSatelite.Core;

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

	// The direction marker for a session row: a coloured disc with a white arrow. The images are shared by every
	// menu rebuild, so callers must not dispose them.
	public static Image? RowIcon(ETrayRowIcon icon)
	{
		switch (icon)
		{
			case ETrayRowIcon.None:
			{
				return null;
			}
			case ETrayRowIcon.ControlledFromPeer:
			{
				return s_controlled.Value;
			}
			case ETrayRowIcon.ControllableFromPeer:
			{
				return s_controllable.Value;
			}
			case ETrayRowIcon.ControllingPeer:
			{
				return s_controlling.Value;
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(icon), icon, "Unknown row icon.");
			}
		}
	}

	private static readonly Lazy<Image> s_controlled = new(() => Arrow(Color.FromArgb(0x2D, 0xA4, 0x4E), point_right: true));
	private static readonly Lazy<Image> s_controllable = new(() => Arrow(Color.FromArgb(0x8C, 0x95, 0x9F), point_right: true));
	private static readonly Lazy<Image> s_controlling = new(() => Arrow(Color.FromArgb(0xE3, 0x74, 0x0B), point_right: false));

	// Draws one marker. It is drawn larger than a menu image so the menu's DPI scaling shrinks it rather than blurring it up.
	private static Bitmap Arrow(Color colour, bool point_right)
	{
		// Fill a disc in the marker colour.
		const int size = 32;
		var bitmap = new Bitmap(size, size);
		using var graphics = Graphics.FromImage(bitmap);
		graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
		using (var fill = new SolidBrush(colour))
			graphics.FillEllipse(fill, 1, 1, size - 2, size - 2);

		// Draw a white arrow across the disc. The shaft and head are laid out for a right-pointing arrow and mirrored for left.
		using var pen = new Pen(Color.White, 4f)
		{
			StartCap = System.Drawing.Drawing2D.LineCap.Round,
			EndCap = System.Drawing.Drawing2D.LineCap.Round,
			LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
		};
		float X(float x)
		{
			// Mirror about the centre for a left-pointing arrow.
			return point_right ? x : size - x;
		}
		graphics.DrawLine(pen, X(9), 16, X(23), 16);
		graphics.DrawLines(pen, [new PointF(X(17), 10), new PointF(X(23), 16), new PointF(X(17), 22)]);
		return bitmap;
	}
}
