using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace CopilotSatelite.Core;

// A single local connection, already bound to the session that authenticated at bootstrap.
public sealed class LocalConnection(Stream stream, StreamReader reader, ConnectionIdentity identity) : IDisposable
{
	// The reader is created during bootstrap and handed over intact. A second reader would be a bug: the first
	// one buffers ahead, so replacing it silently discards whatever frames it had already pulled off the pipe.
	private readonly StreamReader m_reader = reader;
	private readonly StreamWriter m_writer = new(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
	private readonly Stream m_stream = stream;

	public ConnectionIdentity Identity { get; } = identity;

	// Frames are newline-delimited JSON, so an oversized or unterminated frame is bounded by the reader rather
	// than by however much a caller is willing to buffer.
	public async Task<ControlFrame?> ReceiveAsync(CancellationToken cancel)
	{
		var line = await m_reader.ReadLineAsync(cancel).ConfigureAwait(false);
		if (line is null)
			return null;

		return Control.Deserialize(line);
	}

	public async Task SendAsync(ControlFrame frame, CancellationToken cancel)
	{
		await m_writer.WriteLineAsync(Control.Serialize(frame).AsMemory(), cancel).ConfigureAwait(false);
	}

	// A session that has already gone leaves a pipe that cannot be written to, and the writer flushes as it is
	// disposed. Shutting down is not the moment to discover that, so a peer that left first is not an error:
	// there is nothing left to deliver to it and nothing a caller could do about it.
	public void Dispose()
	{
		m_reader.Dispose();

		try
		{
			m_writer.Dispose();
		}
		catch (Exception error) when (error is ObjectDisposedException or IOException)
		{
		}

		m_stream.Dispose();
	}
}

// The per-user local endpoint that session extensions connect to. It never listens on a network interface:
// remote peers reach this machine only through the authenticated peer transport.
public sealed class LocalEndpoint(string pipe_name, BootstrapRegistry registry)
{
	private readonly string m_pipe_name = pipe_name;
	private readonly BootstrapRegistry m_registry = registry;

	// Restricting the pipe to the current account keeps other users on a shared machine from connecting at all,
	// so the bootstrap token only has to distinguish sessions belonging to this user. An explicit DACL is used
	// rather than PipeOptions.CurrentUserOnly because the two are mutually exclusive, and clients still pass
	// CurrentUserOnly so they verify this server is owned by the same account before trusting it.
	public static PipeSecurity CurrentUserOnly()
	{
		var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current identity has no user SID.");
		var security = new PipeSecurity();
		security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
		return security;
	}

	public NamedPipeServerStream CreateListener()
	{
		// A modest buffer lets bootstrap and other small frames complete before the peer resumes reading, while
		// large frames stream through the permanently active read loops without reserving the full protocol
		// limit twice for every listener.
		const int buffer = 64 * 1024;
		return NamedPipeServerStreamAcl.Create(
			m_pipe_name,
			PipeDirection.InOut,
			NamedPipeServerStream.MaxAllowedServerInstances,
			PipeTransmissionMode.Byte,
			PipeOptions.Asynchronous,
			inBufferSize: buffer,
			outBufferSize: buffer,
			CurrentUserOnly());
	}

	// Accepting completes only once the connection has said which session it is. A connection that says nothing
	// intelligible is closed rather than being left open in an unidentified state.
	public async Task<LocalConnection> AcceptAsync(NamedPipeServerStream pipe, CancellationToken cancel)
	{
		await pipe.WaitForConnectionAsync(cancel).ConfigureAwait(false);

		var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
		try
		{
			var identity = Establish(await reader.ReadLineAsync(cancel).ConfigureAwait(false));
			var connection = new LocalConnection(pipe, reader, identity);

			// Whatever was just presented is spent. Handing over the next token before anything else is sent
			// means a session that loses the pipe can prove itself again without enrolling from scratch.
			var renewal = m_registry.Renew(identity);
			await connection.SendAsync(
				Control.Frame(EControlKind.Welcome, Ids.New(), new WelcomeNotice(renewal.Secret, renewal.ExpiresUtc)),
				cancel).ConfigureAwait(false);

			return connection;
		}
		catch
		{
			reader.Dispose();
			pipe.Dispose();
			throw;
		}
	}

	// Works out which session a connection is from what it said first. A session reconnecting presents the
	// token it was given; a session connecting for the first time has none and names itself instead.
	private ConnectionIdentity Establish(string? line)
	{
		// A session on another control version would misread or ignore the bridge's frames, and a request it
		// ignores is never answered. It is refused here so it is never chosen to serve anything.
		var hello = Read(line);
		if (hello.Version != Control.Version)
			throw new BootstrapException(EBootstrapFailure.VersionMismatch, $"This session's Satelite extension speaks control version {hello.Version?.ToString() ?? "unknown"}, but the bridge speaks {Control.Version}. Restart the Copilot session.");

		if (hello.Token is not null)
			return m_registry.Redeem(hello.Token.Trim());

		if (hello.Session is not null)
			return m_registry.Enrol(hello.Session, hello.HostSessionId);

		throw new BootstrapException(EBootstrapFailure.UnknownToken, "This connection presented neither a bootstrap token nor a session to enrol.");
	}

	private static SessionHello Read(string? line)
	{
		if (string.IsNullOrWhiteSpace(line))
			throw new BootstrapException(EBootstrapFailure.UnknownToken, "This connection said nothing when it opened.");

		try
		{
			return JsonSerializer.Deserialize<SessionHello>(line, Protocol.Json)
				?? throw new BootstrapException(EBootstrapFailure.UnknownToken, "This connection opened with an empty greeting.");
		}
		catch (JsonException)
		{
			// Reported as an unrecognised greeting rather than a malformed message, because at this point
			// nothing is known about who sent it and it has earned no right to a detailed answer.
			throw new BootstrapException(EBootstrapFailure.UnknownToken, "This connection opened with something that is not a greeting.");
		}
	}
}
