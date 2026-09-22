#r "nuget: System.Drawing.Common, 9.0.0"

// Builds the application's .ico from the artwork PNG.
//
// The artwork is drawn on an opaque white page, which would show as a white box wherever Windows
// draws the icon on a dark background. The page is removed by flooding inwards from the corners,
// which stops at the artwork's own border and so cannot eat the near-white highlights inside it.
//
// Run from the repository root with: dotnet script tools/MakeIcon.csx

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Windows picks the nearest size and scales anything missing, so every size it asks for at
// standard and high DPI is supplied rather than resampled from a neighbour.
var sizes = new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

var source = Path.Combine("icons", "app.png");
var target = Path.Combine("icons", "app.ico");

var art = Cut(new Bitmap(source));
File.WriteAllBytes(target, Pack(art, sizes));
art.Dispose();
Console.WriteLine($"wrote {target} ({new FileInfo(target).Length} bytes, {sizes.Length} sizes)");

// Above this, a pixel is page rather than artwork. The artwork's own light areas are lavender,
// well below it on at least one channel.
const int PageFloor = 235;

// Below this, an edge pixel holds too little page to be worth fading.
const int EdgeFloor = 170;

// Returns a copy of the artwork with its surrounding page made transparent.
static Bitmap Cut(Bitmap page)
{
	var w = page.Width;
	var h = page.Height;
	var art = new Bitmap(w, h, PixelFormat.Format32bppArgb);

	var pixels = new Color[w, h];
	for (var y = 0; y != h; ++y)
		for (var x = 0; x != w; ++x)
			pixels[x, y] = page.GetPixel(x, y);

	// Flood inwards from the corners so only page connected to the outside is removed.
	var cut = new bool[w, h];
	var queue = new Queue<(int X, int Y)>();
	foreach (var corner in new[] { (0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1) })
		queue.Enqueue(corner);

	while (queue.Count != 0)
	{
		var (x, y) = queue.Dequeue();
		if (x < 0 || y < 0 || x >= w || y >= h || cut[x, y])
			continue;

		if (Lowest(pixels[x, y]) < PageFloor)
			continue;

		cut[x, y] = true;
		queue.Enqueue((x - 1, y));
		queue.Enqueue((x + 1, y));
		queue.Enqueue((x, y - 1));
		queue.Enqueue((x, y + 1));
	}

	for (var y = 0; y != h; ++y)
	{
		for (var x = 0; x != w; ++x)
		{
			var colour = pixels[x, y];
			if (cut[x, y])
			{
				art.SetPixel(x, y, Color.FromArgb(0, colour));
				continue;
			}

			// The artwork was anti-aliased against the page, so pixels along its border are part
			// page and would read as a pale fringe. Fading them by how much page they hold keeps
			// the border smooth instead of trading one artefact for a jagged one.
			var lowest = Lowest(colour);
			if (lowest > EdgeFloor && Beside(cut, x, y, w, h))
			{
				var alpha = 255 * (PageFloor - lowest) / (PageFloor - EdgeFloor);
				art.SetPixel(x, y, Color.FromArgb(Math.Clamp(alpha, 0, 255), colour));
				continue;
			}

			art.SetPixel(x, y, colour);
		}
	}

	page.Dispose();
	return art;
}

// Returns the darkest channel, which is what distinguishes a white page from coloured artwork.
static int Lowest(Color colour)
{
	return Math.Min(colour.R, Math.Min(colour.G, colour.B));
}

// Returns true if any of the four neighbours was removed as page.
static bool Beside(bool[,] cut, int x, int y, int w, int h)
{
	return
		(x > 0 && cut[x - 1, y]) ||
		(y > 0 && cut[x, y - 1]) ||
		(x < w - 1 && cut[x + 1, y]) ||
		(y < h - 1 && cut[x, y + 1]);
}

// Returns the bytes of an .ico holding the artwork at each of the given sizes.
static byte[] Pack(Bitmap art, int[] sizes)
{
	var entries = new List<byte[]>();
	foreach (var size in sizes)
	{
		using var scaled = Scale(art, size);

		// Small sizes are stored uncompressed because some icon readers only understand PNG
		// entries at the large sizes those entries were introduced for.
		entries.Add(size > 64 ? AsPng(scaled) : AsDib(scaled));
	}

	using var stream = new MemoryStream();
	using var writer = new BinaryWriter(stream);

	writer.Write((short)0);
	writer.Write((short)1);
	writer.Write((short)sizes.Length);

	// A size of 256 is recorded as zero because the field is a single byte.
	var offset = 6 + (16 * sizes.Length);
	for (var i = 0; i != sizes.Length; ++i)
	{
		writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
		writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
		writer.Write((byte)0);
		writer.Write((byte)0);
		writer.Write((short)1);
		writer.Write((short)32);
		writer.Write(entries[i].Length);
		writer.Write(offset);
		offset += entries[i].Length;
	}

	foreach (var entry in entries)
		writer.Write(entry);

	writer.Flush();
	return stream.ToArray();
}

// Returns the artwork resampled to a square of the given size.
static Bitmap Scale(Bitmap art, int size)
{
	var scaled = new Bitmap(size, size, PixelFormat.Format32bppArgb);
	using var canvas = Graphics.FromImage(scaled);
	canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
	canvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
	canvas.SmoothingMode = SmoothingMode.HighQuality;
	canvas.CompositingQuality = CompositingQuality.HighQuality;
	canvas.DrawImage(art, new Rectangle(0, 0, size, size));
	return scaled;
}

static byte[] AsPng(Bitmap image)
{
	using var stream = new MemoryStream();
	image.Save(stream, ImageFormat.Png);
	return stream.ToArray();
}

// Returns a bottom-up 32bpp device independent bitmap with the doubled height and trailing mask an
// icon entry requires. The mask is unused because the alpha channel carries transparency, but it
// must still be present and padded to a four byte row.
static byte[] AsDib(Bitmap image)
{
	var size = image.Width;
	using var stream = new MemoryStream();
	using var writer = new BinaryWriter(stream);

	writer.Write(40);
	writer.Write(size);
	writer.Write(size * 2);
	writer.Write((short)1);
	writer.Write((short)32);
	writer.Write(0);
	writer.Write(size * size * 4);
	writer.Write(0);
	writer.Write(0);
	writer.Write(0);
	writer.Write(0);

	for (var y = size - 1; y >= 0; --y)
	{
		for (var x = 0; x != size; ++x)
		{
			var colour = image.GetPixel(x, y);
			writer.Write(colour.B);
			writer.Write(colour.G);
			writer.Write(colour.R);
			writer.Write(colour.A);
		}
	}

	var stride = ((size + 31) / 32) * 4;
	writer.Write(new byte[stride * size]);

	writer.Flush();
	return stream.ToArray();
}
