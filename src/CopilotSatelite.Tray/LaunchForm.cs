using CopilotSatelite.Core;

namespace CopilotSatelite.Tray;

// Chooses a paired machine, one of its repositories and a model, then starts a Copilot session there that a new chat on
// this machine controls. The form does the work itself, so the person can see which step is running and why one failed.
internal sealed class LaunchForm : Form
{
	// Reads a paired machine's repositories.
	public delegate Task<PeerProjects> LoadProjects(PairedPeer peer, CancellationToken cancel);

	// Reads the models a paired machine's Copilot app can run, its default first.
	public delegate Task<IReadOnlyList<CopilotModel>> LoadModels(PairedPeer peer, CancellationToken cancel);

	// Starts the remote session on the chosen repository and model, and the local chat that controls it. A null model
	// means the other machine's default.
	public delegate Task<ConnectedSession> Launch(PairedPeer peer, CopilotProject project, string? model, IProgress<ELaunchStep>? progress, CancellationToken cancel);

	// How long the whole launch may take. Each new session can take a minute to start.
	private static readonly TimeSpan Patience = TimeSpan.FromMinutes(4);

	private readonly LoadProjects m_load_projects;
	private readonly LoadModels m_load_models;
	private readonly Launch m_launch;
	private readonly CancellationTokenSource m_closing = new();
	private readonly ComboBox m_machines;
	private readonly TextBox m_filter;
	private readonly ListBox m_projects;
	private readonly ComboBox m_models;
	private readonly Label m_status;
	private readonly Button m_create;
	private CancellationTokenSource? m_loading;
	private PeerProjects? m_available;
	private bool m_busy;

	// The paired machine and repository the session was started on, or null if it was not.
	public (PairedPeer peer, CopilotProject project)? Started { get; private set; }

	public LaunchForm(IReadOnlyList<PairedPeer> machines, LoadProjects load_projects, LoadModels load_models, Launch launch)
	{
		// The lists for a machine arrive from that machine after it is chosen, so they start empty.
		DialogVisuals.Configure(this, "Start a session on another machine", new Size(560, 640));
		m_load_projects = load_projects;
		m_load_models = load_models;
		m_launch = launch;

		m_machines = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_filter = new TextBox { PlaceholderText = "Filter repositories" };
		m_projects = new ListBox { IntegralHeight = false, Dock = DockStyle.Fill };
		m_models = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
		m_status = DialogVisuals.InformationPanel(string.Empty);
		DialogVisuals.StyleField(m_machines);
		DialogVisuals.StyleField(m_filter);
		DialogVisuals.StyleField(m_models);
		foreach (var machine in machines)
			m_machines.Items.Add(new MachineChoice(machine));

		m_machines.SelectedIndexChanged += async (_, _) => await LoadAsync();
		m_filter.TextChanged += (_, _) => ShowProjects();
		m_projects.DoubleClick += (_, _) => Create();
		m_projects.SelectedIndexChanged += (_, _) => UpdateCreate();

		m_create = new Button { Text = "Create", Enabled = false };
		var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
		m_create.Click += (_, _) => Create();

		// Machine, then repository filter and list, then model, then the status of the current step.
		var content = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24, 18, 24, 18),
			ColumnCount = 1,
			RowCount = 8,
		};
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 47F));
		content.RowStyles.Add(new RowStyle(SizeType.Absolute, 90F));
		content.Controls.Add(DialogVisuals.FieldLabel("Machine"), 0, 0);
		content.Controls.Add(m_machines, 0, 1);
		content.Controls.Add(DialogVisuals.FieldLabel("Repository"), 0, 2);
		content.Controls.Add(m_filter, 0, 3);
		content.Controls.Add(m_projects, 0, 4);
		content.Controls.Add(DialogVisuals.FieldLabel("Model"), 0, 5);
		content.Controls.Add(m_models, 0, 6);
		content.Controls.Add(m_status, 0, 7);

		Controls.Add(content);
		Controls.Add(DialogVisuals.ActionBar(m_create, cancel));
		Controls.Add(DialogVisuals.Header(
			"Start a session on another machine",
			"Choose a machine and repository. A Copilot session starts there, and a new chat on this PC controls it."));

		AcceptButton = m_create;
		CancelButton = cancel;
		Shown += (_, _) =>
		{
			// Selecting the first machine starts loading its lists.
			if (m_machines.Items.Count != 0)
				m_machines.SelectedIndex = 0;
			else
				m_status.Text = "No machines are paired with this PC. Use Add a machine… first.";
		};
		FormClosing += (_, _) => m_closing.Cancel();
	}

	protected override void Dispose(bool disposing)
	{
		// The tokens are only used by work this form started.
		if (disposing)
		{
			m_loading?.Dispose();
			m_closing.Dispose();
		}

		base.Dispose(disposing);
	}

	// Reads the selected machine's repositories and models and shows them. A newer selection abandons an older load.
	private async Task LoadAsync()
	{
		// Start from empty lists so nothing from the previous machine can be chosen.
		if (m_machines.SelectedItem is not MachineChoice choice)
			return;

		m_loading?.Cancel();
		m_loading?.Dispose();
		m_loading = CancellationTokenSource.CreateLinkedTokenSource(m_closing.Token);
		var loading = m_loading.Token;
		var peer = choice.Peer;
		m_available = null;
		m_projects.Items.Clear();
		m_models.Items.Clear();
		m_models.Items.Add(new ModelChoice(null, "Copilot's default"));
		m_models.SelectedIndex = 0;
		m_status.Text = $"Reading the repositories on {peer.DisplayName}…";
		Text = $"Start a session on {peer.DisplayName}";
		UpdateCreate();

		// Repositories and models are read together. A machine that cannot list models still offers its default.
		var projects = m_load_projects(peer, loading);
		var models = m_load_models(peer, loading);
		try
		{
			var available = await projects;
			if (loading.IsCancellationRequested)
				return;

			m_available = available;
			ShowProjects();
			m_status.Text = m_available.Projects.Count != 0
				? $"The session uses the repository's existing checkout on {peer.DisplayName}, on whatever branch it has checked out."
				: $"No repositories are configured in Copilot on {peer.DisplayName}. Add one in the Copilot app there first.";
		}
		catch (OperationCanceledException) when (loading.IsCancellationRequested)
		{
			return;
		}
		catch (Exception error)
		{
			m_status.Text = $"The repositories on {peer.DisplayName} could not be read.\n{error.Message}";
		}

		try
		{
			// Keep "Copilot's default" first; the other machine lists its own default first too.
			var listed = await models;
			if (loading.IsCancellationRequested)
				return;

			foreach (var model in listed)
				m_models.Items.Add(new ModelChoice(model.Id, model.Name));
		}
		catch (Exception) when (!loading.IsCancellationRequested)
		{
			// Choosing a model is optional, so the default alone is enough.
		}
		catch (OperationCanceledException)
		{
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
		m_create.Enabled = !m_busy && m_available != null && m_projects.SelectedItem != null;
	}

	// Starts the sessions, reporting each step until they are connected or one fails.
	private async void Create()
	{
		// Ignore a second click while a launch is running.
		if (m_busy || m_available == null || m_projects.SelectedItem is not ProjectChoice choice || m_machines.SelectedItem is not MachineChoice machine)
			return;

		var peer = machine.Peer;
		var model = (m_models.SelectedItem as ModelChoice)?.Id;
		SetBusy(true);
		try
		{
			// Report steps by name so a failure can be read against the last one shown.
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(m_closing.Token);
			timeout.CancelAfter(Patience);
			var progress = new Progress<ELaunchStep>(step => m_status.Text = Describe(step, peer, choice.Project));
			await m_launch(peer, choice.Project, model, progress, timeout.Token);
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

		// A failed launch can be retried, possibly with other choices.
		SetBusy(false);
	}

	// Locks the choices while a launch runs, so what is shown is what was started.
	private void SetBusy(bool busy)
	{
		m_busy = busy;
		m_machines.Enabled = !busy;
		m_filter.Enabled = !busy;
		m_projects.Enabled = !busy;
		m_models.Enabled = !busy;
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

	// Shows a paired machine by name.
	private sealed class MachineChoice(PairedPeer peer)
	{
		public PairedPeer Peer { get; } = peer;

		public override string ToString()
		{
			return Peer.DisplayName;
		}
	}

	// Shows a model by name. A null id stands for the other machine's default.
	private sealed class ModelChoice(string? id, string name)
	{
		public string? Id { get; } = id;

		public override string ToString()
		{
			return name;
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
