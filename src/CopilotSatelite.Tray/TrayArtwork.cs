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
	// this machine that another controls. When control is active, the session's PC is green and the other is blue; otherwise both are gray. The images are shared by every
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

	// Each PC is drawn from a light and a dark shade of one colour. An active link shows the row's session end as a green PC
	// and the other end as a blue PC; an inactive link draws both PCs in gray.
	private readonly record struct Shade(Color Light, Color Dark, Color Glass);
	private static readonly Shade s_green = new(Color.FromArgb(0x4A, 0xC2, 0x6B), Color.FromArgb(0x1A, 0x7F, 0x37), Color.FromArgb(0xE6, 0xF6, 0xEA));
	private static readonly Shade s_blue = new(Color.FromArgb(0x54, 0xA3, 0xF5), Color.FromArgb(0x0B, 0x5C, 0xC4), Color.FromArgb(0xE4, 0xF0, 0xFD));
	private static readonly Shade s_gray = new(Color.FromArgb(0xA8, 0xB0, 0xB8), Color.FromArgb(0x6E, 0x77, 0x81), Color.FromArgb(0xF0, 0xF2, 0xF4));
	private static readonly Color s_active_cable = Color.FromArgb(0x76, 0x80, 0x8A);
	private static readonly Color s_inactive_cable = Color.FromArgb(0x9A, 0xA2, 0xAB);
	private static readonly Lazy<Image> s_controlled = new(() => Network(large_top_left: false, s_green, s_blue, s_active_cable));
	private static readonly Lazy<Image> s_controllable = new(() => Network(large_top_left: false, s_gray, s_gray, s_inactive_cable));
	private static readonly Lazy<Image> s_controlling = new(() => Network(large_top_left: true, s_green, s_blue, s_active_cable));

	// Draws one marker with the large PC in 'large' shade and the small PC in 'small' shade. It is drawn larger than a menu
	// image so the menu's DPI scaling shrinks it rather than blurring it up.
	private static Bitmap Network(bool large_top_left, Shade large, Shade small, Color cable_colour)
	{
		// Lay out a large and a small PC in opposite corners of the image.
		const int size = 32;
		var bitmap = new Bitmap(size, size);
		using var graphics = Graphics.FromImage(bitmap);
		graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
		graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
		var large_size = new SizeF(19, 14);
		var small_size = new SizeF(14, 10);
		var top_left = large_top_left ? large_size : small_size;
		var bottom_right = large_top_left ? small_size : large_size;
		var top_left_screen = new RectangleF(1, 1, top_left.Width, top_left.Height);
		var bottom_right_screen = new RectangleF(size - 1 - bottom_right.Width, size - 4 - bottom_right.Height, bottom_right.Width, bottom_right.Height);

		// Join the PCs with an elbowed cable, drawn first so the PCs sit on top of its ends. It leaves the top-left PC's stand
		// and enters the bottom-right PC's left side.
		using var cable = new Pen(cable_colour, 2f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
		var start_x = top_left_screen.X + top_left_screen.Width / 2;
		var end_y = bottom_right_screen.Y + bottom_right_screen.Height / 2;
		graphics.DrawLines(cable, [new PointF(start_x, top_left_screen.Bottom), new PointF(start_x, end_y), new PointF(bottom_right_screen.X, end_y)]);

		// Draw each PC on top.
		Monitor(graphics, large_top_left ? large : small, top_left_screen);
		Monitor(graphics, large_top_left ? small : large, bottom_right_screen);
		return bitmap;
	}

	// Draws one PC as a monitor: a rounded bezel shaded from light to dark, a tinted glass panel with a soft highlight, and a
	// neck and base below it.
	private static void Monitor(Graphics graphics, Shade shade, RectangleF screen)
	{
		// The bezel is shaded top to bottom and outlined in the dark shade so it keeps a crisp edge when shrunk.
		using var bezel_path = RoundedRect(screen, 2f);
		using var bezel = new System.Drawing.Drawing2D.LinearGradientBrush(screen, shade.Light, shade.Dark, System.Drawing.Drawing2D.LinearGradientMode.Vertical);
		graphics.FillPath(bezel, bezel_path);
		using var outline = new Pen(shade.Dark, 1f);
		graphics.DrawPath(outline, bezel_path);

		// The glass is the pale tint of the colour, with a lighter band across its upper half to suggest a reflection.
		var inset = Math.Max(2f, screen.Width / 8);
		var glass = RectangleF.Inflate(screen, -inset, -inset);
		using var glass_brush = new System.Drawing.Drawing2D.LinearGradientBrush(glass, Color.White, shade.Glass, System.Drawing.Drawing2D.LinearGradientMode.ForwardDiagonal);
		graphics.FillRectangle(glass_brush, glass);
		using var highlight = new SolidBrush(Color.FromArgb(0x70, Color.White));
		graphics.FillRectangle(highlight, glass.X, glass.Y, glass.Width, glass.Height * 0.4f);

		// The stand is a short neck and a rounded base centred under the screen, in the dark shade.
		var centre = screen.X + screen.Width / 2;
		var neck = Math.Max(1.5f, screen.Height / 7);
		var base_half = screen.Width / 4;
		using var stand = new SolidBrush(shade.Dark);
		graphics.FillRectangle(stand, centre - neck / 2, screen.Bottom, neck, 2);
		using var base_path = RoundedRect(new RectangleF(centre - base_half, screen.Bottom + 2, base_half * 2, 1.5f), 0.75f);
		graphics.FillPath(stand, base_path);
	}

	// Returns a closed path for 'rect' with corners of the given radius.
	private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(RectangleF rect, float radius)
	{
		// Trace the four corner arcs clockwise from the top left; the path closes the straight edges between them.
		var diameter = radius * 2;
		var path = new System.Drawing.Drawing2D.GraphicsPath();
		path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
		path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
		path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
		path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
		path.CloseFigure();
		return path;
	}
}
