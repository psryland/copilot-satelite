using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Chooses a repository on a paired machine and starts a Copilot session there that a new chat on this machine controls.
// The form does the work itself, so the person can see which step is running and why one failed.
internal sealed class LaunchForm : Form
{
	// Reads the paired machine's repositories.
	public delegate Task<PeerProjects> LoadProjects(CancellationToken cancel);

	// Starts the remote session on the chosen repository and the local chat that controls it.
	public delegate Task<ConnectedSession> Launch(PairedPeer peer, CopilotProject project, IProgress<ELaunchStep> progress, CancellationToken cancel);

	// How long the whole launch may take. Each new session can take a minute to start.
	private static readonly TimeSpan Patience = TimeSpan.FromMinutes(4);

	private readonly LoadProjects m_load;
	private readonly Launch m_launch;
	private readonly CancellationTokenSource m_closing = new();
	private readonly TextBox m_filter;
	private readonly ListBox m_projects;
	private readonly Label m_status;
	private readonly Button m_create;
	private PeerProjects? m_available;
	private bool m_busy;

	// The paired machine and repository the session was started on, or null if it was not.
	public (PairedPeer peer, CopilotProject project)? Started { get; private set; }

	public LaunchForm(LoadProjects load, Launch launch)
	{
		// The repository list arrives from the other machine after the form is shown, so the controls start empty.
		DialogVisuals.Configure(this, "Start a session on another machine", new Size(560, 520));
		m_load = load;
		m_launch = launch;

		m_filter = new TextBox { PlaceholderText = "Filter repositories" };
		m_projects = new ListBox { IntegralHeight = false, Dock = DockStyle.Fill };
		m_status = DialogVisuals.InformationPanel("Reading the repositories on the other machine…");
		DialogVisuals.StyleField(m_filter);
		m_filter.TextChanged += (_, _) => ShowProjects();
		m_projects.DoubleClick += (_, _) => Create();
		m_projects.SelectedIndexChanged += (_, _) => UpdateCreate();

		m_create = new Button { Text = "Create", Enabled = false };
		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
		m_create.Click += (_, _) => Create();

		// Filter, list, then the status of the current step.
		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 4,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 90F));
		content.Controls.Add(DialogVisuals.FieldLabel("Repository"), 0, 0);
		content.Controls.Add(m_filter, 0, 1);
		content.Controls.Add(m_projects, 0, 2);
		content.Controls.Add(m_status, 0, 3);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(m_create, cancel));
		Controls.Add(DialogVisuals.Header(
			"Start a session on another machine",
			"Choose a repository. A Copilot session starts there, and a new chat on this PC controls it."));

		AcceptButton = m_create;
		CancelButton = cancel;
		Shown += async (_, _) => await LoadAsync();
		FormClosing += (_, _) => m_closing.Cancel();
	}

	protected override void Dispose(bool disposing)
	{
		// The token is only used by work this form started.
		if (disposing)
			m_closing.Dispose();

		base.Dispose(disposing);
	}

	// Reads the repositories from the paired machine and shows them.
	private async Task LoadAsync()
	{
		try
		{
			// The header names the machine once it is known which one answered.
			m_available = await m_load(m_closing.Token);
			Text = $"Start a session on {m_available.Peer.DisplayName}";
			ShowProjects();
			m_status.Text = m_available.Projects.Count != 0
				? $"The session uses the repository's existing checkout on {m_available.Peer.DisplayName}, on whatever branch it has checked out."
				: $"No repositories are configured in Copilot on {m_available.Peer.DisplayName}. Add one in the Copilot app there first.";
		}
		catch (OperationCanceledException) when (m_closing.IsCancellationRequested)
		{
		}
		catch (Exception error)
		{
			m_status.Text = $"The repositories could not be read.\n{error.Message}";
		}
	}

	// Lists the repositories that match the filter, keeping the selection where it still matches.
	private void ShowProjects()
	{
		// Nothing to show until the other machine has answered.
		if (m_available == null)
			return;

		var selected = m_projects.SelectedItem as ProjectChoice;
		var filter = m_filter.Text.Trim();
		m_projects.BeginUpdate();
		m_projects.Items.Clear();
		foreach (var project in m_available.Projects
			.Where(p => filter.Length == 0 || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || (p.Repository?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
			.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
			m_projects.Items.Add(new ProjectChoice(project));

		// Keep the previous choice, or choose the first, so Create works without an extra click.
		var index = selected == null ? -1 : m_projects.Items.Cast<ProjectChoice>().ToList().FindIndex(c => c.Project.Id == selected.Project.Id);
		m_projects.SelectedIndex = index >= 0 ? index : m_projects.Items.Count != 0 ? 0 : -1;
		m_projects.EndUpdate();
		UpdateCreate();
	}

	private void UpdateCreate()
	{
		m_create.Enabled = !m_busy && m_projects.SelectedItem != null;
	}

	// Starts the sessions, reporting each step until they are connected or one fails.
	private async void Create()
	{
		// Ignore a second click while a launch is running.
		if (m_busy || m_available == null || m_projects.SelectedItem is not ProjectChoice choice)
			return;

		var peer = m_available.Peer;
		m_busy = true;
		m_filter.Enabled = false;
		m_projects.Enabled = false;
		UpdateCreate();
		try
		{
			// Report steps by name so a failure can be read against the last one shown.
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(m_closing.Token);
			timeout.CancelAfter(Patience);
			var progress = new Progress<ELaunchStep>(step => m_status.Text = Describe(step, peer, choice.Project));
			await m_launch(peer, choice.Project, progress, timeout.Token);
			Started = (peer, choice.Project);
			DialogResult = DialogResult.OK;
			Close();
			return;
		}
		catch (OperationCanceledException) when (m_closing.IsCancellationRequested)
		{
			return;
		}
		catch (OperationCanceledException)
		{
			m_status.Text = $"{m_status.Text}\nThis took too long and was stopped. Check both PCs, then try again.";
		}
		catch (Exception error)
		{
			m_status.Text = $"{m_status.Text}\nFailed: {error.Message}";
		}

		// A failed launch can be retried, possibly on another repository.
		m_busy = false;
		m_filter.Enabled = true;
		m_projects.Enabled = true;
		UpdateCreate();
	}

	// The status line for one launch step.
	private static string Describe(ELaunchStep step, PairedPeer peer, CopilotProject project)
	{
		switch (step)
		{
			case ELaunchStep.StartingRemote:
			{
				return $"Starting a Copilot session on {project.Name} on {peer.DisplayName}…";
			}
			case ELaunchStep.StartingLocal:
			{
				return "Starting a Copilot chat on this PC to control it…";
			}
			case ELaunchStep.Connecting:
			{
				return "Connecting the chat to the session…";
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(step), step, "Unknown launch step.");
			}
		}
	}

	// Shows a repository's name and, when it differs, the GitHub repository it comes from.
	private sealed class ProjectChoice(CopilotProject project)
	{
		public CopilotProject Project { get; } = project;

		public override string ToString()
		{
			// The GitHub name tells apart two checkouts with the same folder name.
			return Project.Repository is { } repository && !string.Equals(repository, Project.Name, StringComparison.OrdinalIgnoreCase)
				? $"{Project.Name} ({repository})"
				: Project.Name;
		}
	}
}
