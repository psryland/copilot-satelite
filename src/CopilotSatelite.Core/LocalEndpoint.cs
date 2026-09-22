using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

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

	public void Dispose()
	{
		m_reader.Dispose();
		m_writer.Dispose();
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
		// The buffers must hold a complete frame. With no buffer every write becomes a rendezvous that blocks
		// until the peer happens to be mid-read, which deadlocks whenever one side sends before the other has
		// returned to its read loop.
		var buffer = Protocol.MaxPayloadBytes * 2;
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

	// Accepting completes only once the connection has proved which session it is. A connection that fails
	// bootstrap is closed rather than being left open in an unidentified state.
	public async Task<LocalConnection> AcceptAsync(NamedPipeServerStream pipe, CancellationToken cancel)
	{
		await pipe.WaitForConnectionAsync(cancel).ConfigureAwait(false);

		var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
		try
		{
			var secret = await reader.ReadLineAsync(cancel).ConfigureAwait(false);
			var identity = m_registry.Redeem(secret?.Trim());
			var connection = new LocalConnection(pipe, reader, identity);

			// The token just presented is spent. Handing over the next one before anything else is sent means a
			// session that loses the pipe can always prove itself again without a human re-registering it.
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
}
