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

	// The direction marker for a session row: two linked PCs, one at the top left and one at the bottom right. The larger PC
	// shows which end the row's session is on: top left for a session this machine controls, bottom right for a session on
	// this machine that another controls. Green means control is active, gray that it is not. The images are shared by every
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

	private static readonly Color s_active = Color.FromArgb(0x2D, 0xA4, 0x4E);
	private static readonly Color s_inactive = Color.FromArgb(0x8C, 0x95, 0x9F);
	private static readonly Lazy<Image> s_controlled = new(() => Network(s_active, large_top_left: false));
	private static readonly Lazy<Image> s_controllable = new(() => Network(s_inactive, large_top_left: false));
	private static readonly Lazy<Image> s_controlling = new(() => Network(s_active, large_top_left: true));

	// Draws one marker. It is drawn larger than a menu image so the menu's DPI scaling shrinks it rather than blurring it up.
	private static Bitmap Network(Color colour, bool large_top_left)
	{
		// Lay out a large and a small PC in opposite corners of the image.
		const int size = 32;
		var bitmap = new Bitmap(size, size);
		using var graphics = Graphics.FromImage(bitmap);
		graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
		var large = new SizeF(19, 14);
		var small = new SizeF(14, 10);
		var top_left = large_top_left ? large : small;
		var bottom_right = large_top_left ? small : large;
		var top_left_screen = new RectangleF(1, 1, top_left.Width, top_left.Height);
		var bottom_right_screen = new RectangleF(size - 1 - bottom_right.Width, size - 4 - bottom_right.Height, bottom_right.Width, bottom_right.Height);

		// Join the PCs with an elbowed cable, drawn first so the PCs sit on top of its ends. It leaves the top-left PC's stand
		// and enters the bottom-right PC's left side.
		using var cable = new Pen(colour, 2.5f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
		var start_x = top_left_screen.X + top_left_screen.Width / 2;
		var end_y = bottom_right_screen.Y + bottom_right_screen.Height / 2;
		graphics.DrawLines(cable, [new PointF(start_x, top_left_screen.Bottom), new PointF(start_x, end_y), new PointF(bottom_right_screen.X, end_y)]);

		// Draw each PC on top.
		Monitor(graphics, colour, top_left_screen);
		Monitor(graphics, colour, bottom_right_screen);
		return bitmap;
	}

	// Draws one PC as a filled monitor screen with a lighter inner panel, a neck and a base below it.
	private static void Monitor(Graphics graphics, Color colour, RectangleF screen)
	{
		// The screen is solid with a light panel inset so it still reads as a monitor when shrunk to menu size.
		using var fill = new SolidBrush(colour);
		graphics.FillRectangle(fill, screen);
		var inset = Math.Max(2f, screen.Width / 8);
		using var panel = new SolidBrush(Color.FromArgb(0xE8, 0xF0, 0xEA));
		graphics.FillRectangle(panel, RectangleF.Inflate(screen, -inset, -inset));

		// The stand is a short neck and a base centred under the screen.
		var centre = screen.X + screen.Width / 2;
		var neck = Math.Max(1.5f, screen.Height / 7);
		var base_half = screen.Width / 4;
		graphics.FillRectangle(fill, centre - neck / 2, screen.Bottom, neck, 2);
		graphics.FillRectangle(fill, centre - base_half, screen.Bottom + 2, base_half * 2, 1.5f);
	}
}