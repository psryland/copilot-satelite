namespace CopilotSatelite.Tray;

// Provides one visual language for the small task dialogs shown by the tray application.
internal static class DialogVisuals
{
	public static readonly Color Canvas = Color.FromArgb(246, 248, 251);
	public static readonly Color Surface = Color.White;
	public static readonly Color Primary = Color.FromArgb(37, 99, 235);
	public static readonly Color PrimaryText = Color.White;
	public static readonly Color Heading = Color.FromArgb(24, 32, 47);
	public static readonly Color BodyText = Color.FromArgb(71, 85, 105);
	public static readonly Color MutedText = Color.FromArgb(100, 116, 139);
	public static readonly Color Border = Color.FromArgb(214, 220, 229);
	public static readonly Color Information = Color.FromArgb(239, 246, 255);
	public static readonly Color Error = Color.FromArgb(254, 242, 242);

	// Applies the common window behavior and DPI scaling used by task dialogs.
	public static void Configure(Form form, string title, Size client_size)
	{
		form.Text = title;
		form.Icon = TrayArtwork.Large();
		form.StartPosition = FormStartPosition.CenterScreen;
		form.ClientSize = client_size;
		form.MinimumSize = form.Size;
		form.MinimizeBox = false;
		form.MaximizeBox = false;
		form.FormBorderStyle = FormBorderStyle.FixedDialog;
		form.AutoScaleMode = AutoScaleMode.Dpi;
		form.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
		form.BackColor = Canvas;
	}

	// Creates the title area that explains the purpose of a dialog before presenting its controls.
	public static Control Header(string title, string subtitle)
	{
		var layout = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			Height = 92,
			BackColor = Surface,
			Padding = new Padding(24, 16, 24, 14),
			ColumnCount = 1,
			RowCount = 2,
		};
		layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
		layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

		var heading = new Label
		{
			Dock = DockStyle.Fill,
			Text = title,
			Font = new Font("Segoe UI Semibold", 15F, FontStyle.Regular, GraphicsUnit.Point),
			ForeColor = Heading,
			TextAlign = ContentAlignment.MiddleLeft,
		};
		var description = new Label
		{
			Dock = DockStyle.Fill,
			Text = subtitle,
			ForeColor = BodyText,
			TextAlign = ContentAlignment.TopLeft,
		};

		layout.Controls.Add(heading, 0, 0);
		layout.Controls.Add(description, 0, 1);
		return layout;
	}

	// Creates the bottom action area with conventional right-aligned primary and secondary buttons.
	public static Control ActionBar(Button primary, Button secondary)
	{
		StyleButton(primary, true);
		StyleButton(secondary, false);

		var actions = new FlowLayoutPanel
		{
			Dock = DockStyle.Bottom,
			Height = 68,
			BackColor = Surface,
			FlowDirection = FlowDirection.RightToLeft,
			WrapContents = false,
			Padding = new Padding(16),
		};
		actions.Controls.Add(primary);
		actions.Controls.Add(secondary);
		return actions;
	}

	// Creates a compact label for a field without competing with the dialog heading.
	public static Label FieldLabel(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			Text = text,
			Font = new Font("Segoe UI Semibold", 9F, FontStyle.Regular, GraphicsUnit.Point),
			ForeColor = Heading,
			TextAlign = ContentAlignment.BottomLeft,
			Margin = new Padding(0),
		};
	}

	// Gives editable and selectable fields consistent spacing and borders.
	public static void StyleField(Control field)
	{
		field.Dock = DockStyle.Fill;
		field.Margin = new Padding(0, 5, 0, 10);
		field.Font = new Font("Segoe UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
	}

	// Creates a quiet explanatory panel that remains visually separate from editable content.
	public static Label InformationPanel(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			Text = text,
			BackColor = Information,
			ForeColor = BodyText,
			Padding = new Padding(14, 11, 14, 11),
			TextAlign = ContentAlignment.MiddleLeft,
			Margin = new Padding(0, 4, 0, 0),
		};
	}

	// Distinguishes the commit action while keeping the secondary action familiar and unobtrusive.
	private static void StyleButton(Button button, bool primary)
	{
		button.AutoSize = false;
		button.Size = new Size(108, 36);
		button.Margin = new Padding(8, 0, 0, 0);
		button.FlatStyle = FlatStyle.Flat;
		button.FlatAppearance.BorderSize = 1;
		button.Cursor = Cursors.Hand;
		button.BackColor = primary ? Primary : Surface;
		button.ForeColor = primary ? PrimaryText : Heading;
		button.FlatAppearance.BorderColor = primary ? Primary : Border;
	}
}
